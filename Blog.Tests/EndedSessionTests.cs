using System.Text.RegularExpressions;
using Blog.Core.Interfaces;
using Blog.Core.Services;
using Dapper;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Blog.Tests;

/// <summary>
/// "Sign out" ends the sign-in on the server, so a copied cookie stops working, and no sign-in outlives 30 days however
/// often it is renewed (E2E + VAPT pass, 2026-12-13: Sign out only deleted the browser's copy of a stateless cookie).
/// </summary>
public class EndedSessionTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;
    public EndedSessionTests(WebApplicationFactory<Program> factory) => _factory = factory;

    private static string Read(params string[] parts)
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "Blog.slnx"))) dir = Path.GetDirectoryName(dir);
        return File.ReadAllText(Path.Combine([dir!, .. parts]));
    }

    private static readonly DateTime Now = new(2026, 12, 13, 12, 0, 0, DateTimeKind.Utc);

    // ── Pure rules ────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void A_sign_in_lasts_at_most_thirty_days()
    {
        Assert.Equal(TimeSpan.FromDays(30), DeskSessionRules.MaxAge);
        Assert.True(DeskSessionRules.KeepEndedFor > DeskSessionRules.MaxAge);   // a record outlives every cookie it could refuse

        Assert.False(DeskSessionRules.IsPastMaxAge(DeskSessionRules.SignedInValue(Now), Now));
        Assert.False(DeskSessionRules.IsPastMaxAge(DeskSessionRules.SignedInValue(Now.AddDays(-29)), Now));
        Assert.True(DeskSessionRules.IsPastMaxAge(DeskSessionRules.SignedInValue(Now.AddDays(-30)), Now));
        Assert.True(DeskSessionRules.IsPastMaxAge(DeskSessionRules.SignedInValue(Now.AddDays(-400)), Now));
    }

    [Theory]
    [InlineData(null, false)]                       // a cookie from before this change keeps its sliding expiry
    [InlineData("", false)]
    [InlineData("not-a-number", false)]
    [InlineData("99999999999999999", true)]         // outside the representable range: refused
    public void Missing_or_odd_sign_in_times(string? value, bool refused) =>
        Assert.Equal(refused, DeskSessionRules.IsPastMaxAge(value, Now));

    [Fact]
    public void A_sign_in_time_in_the_future_is_refused_beyond_clock_skew()
    {
        Assert.False(DeskSessionRules.IsPastMaxAge(DeskSessionRules.SignedInValue(Now.AddMinutes(2)), Now));
        Assert.True(DeskSessionRules.IsPastMaxAge(DeskSessionRules.SignedInValue(Now.AddHours(1)), Now));
    }

    [Fact]
    public void Session_ids_are_parsed_strictly()
    {
        var id = Guid.NewGuid();
        Assert.Equal(id, DeskSessionRules.SessionId(id.ToString()));
        Assert.Null(DeskSessionRules.SessionId(null));
        Assert.Null(DeskSessionRules.SessionId("x"));
        Assert.Null(DeskSessionRules.SessionId(Guid.Empty.ToString()));
    }

    // ── Wiring ────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Each_desk_sign_in_carries_its_own_id_and_time_but_api_tokens_do_not()
    {
        var src = Read("Blog.Web", "Services", "UserSignInService.cs");
        var signIn = src[src.IndexOf("public async Task SignInAsync", StringComparison.Ordinal)..];
        Assert.Contains("DeskSessionRules.SessionIdClaim, Guid.NewGuid()", signIn);
        Assert.Contains("DeskSessionRules.SignedInClaim", signIn);
        var shared = src[..src.IndexOf("public async Task SignInAsync", StringComparison.Ordinal)];
        Assert.DoesNotContain("SessionIdClaim", shared);   // Claims() also builds API tokens
    }

    [Fact]
    public void Sign_out_records_the_session_and_the_validator_refuses_it_on_both_accept_paths()
    {
        var account = Read("Blog.Web", "Controllers", "AccountController.cs");
        var logout = account[account.IndexOf("public async Task<IActionResult> Logout()", StringComparison.Ordinal)..];
        logout = logout[..logout.IndexOf("return RedirectToAction", StringComparison.Ordinal)];
        Assert.Contains("IEndedSessionRepository>().EndAsync(sessionId", logout);
        Assert.Contains("DeskSessionValidator.MarkEnded(", logout);
        Assert.True(logout.IndexOf("EndAsync(", StringComparison.Ordinal) < logout.IndexOf("SignOutAsync(", StringComparison.Ordinal));

        var validator = Read("Blog.Web", "Services", "DeskSessionValidator.cs");
        Assert.Equal(2, Regex.Matches(validator, @"\{ await RefuseIfEndedAsync\(ctx, cache\); return; \}").Count);
        Assert.Contains("DeskSessionRules.IsPastMaxAge(", validator);
        Assert.DoesNotMatch(@"if \(!IssuedBefore\(ctx, \w+\)\) return;", validator);   // no accept path skips the session check
    }

    [Fact]
    public void Ended_sessions_are_pruned_nightly_and_never_backed_up()
    {
        Assert.Contains("IScheduledJob, Blog.Web.Services.Jobs.EndedSessionPruneJob>", Read("Blog.Web", "Program.cs"));
        Assert.Contains("DeskSessionRules.KeepEndedFor", Read("Blog.Web", "Services", "Jobs", "EndedSessionPruneJob.cs"));
        Assert.DoesNotContain("EndedSessions", BackupFormat.TablesToBackUp(includeAnalytics: true));
    }

    [Fact]
    public void The_table_is_in_all_three_schema_places()
    {
        Assert.Contains("CREATE TABLE dbo.EndedSessions", Read("DBScripts", "init.sql"));
        Assert.Contains("CREATE TABLE dbo.EndedSessions", Read("Blog.Infrastructure", "Data", "MigrationService.cs"));
        Assert.Contains("CREATE TABLE dbo.EndedSessions", Read("DBScripts", "2026-12-13_create-ended-sessions-table.sql"));
    }

    // ── Repository (dev database) ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Ending_a_session_is_recorded_once_and_pruned_by_age()
    {
        if (!TestDatabase.Available(_factory)) return;   // no database on this machine: skip
        var cs = _factory.Services.GetRequiredService<IConfiguration>().GetConnectionString("DefaultConnection");
        await using var conn = new SqlConnection(cs);
        var userId = await conn.ExecuteScalarAsync<Guid?>("SELECT TOP 1 Id FROM Users ORDER BY CreatedAt");
        if (userId is null) return;
        var fresh = Guid.NewGuid();
        var old = Guid.NewGuid();
        try
        {
            using var scope = _factory.Services.CreateScope();
            var repo = scope.ServiceProvider.GetRequiredService<IEndedSessionRepository>();
            Assert.False(await repo.IsEndedAsync(fresh));
            await repo.EndAsync(fresh, userId.Value, DateTime.UtcNow);
            await repo.EndAsync(fresh, userId.Value, DateTime.UtcNow);   // twice is harmless
            await repo.EndAsync(old, userId.Value, DateTime.UtcNow.AddDays(-40));
            Assert.True(await repo.IsEndedAsync(fresh));
            Assert.Equal(1, await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM EndedSessions WHERE SessionId = @fresh", new { fresh }));

            await repo.PruneAsync(DateTime.UtcNow - DeskSessionRules.KeepEndedFor);
            Assert.False(await repo.IsEndedAsync(old));
            Assert.True(await repo.IsEndedAsync(fresh));
        }
        finally
        {
            await conn.ExecuteAsync("DELETE FROM EndedSessions WHERE SessionId IN (@fresh, @old)", new { fresh, old });
        }
    }
}

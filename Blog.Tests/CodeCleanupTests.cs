using System.Net;
using System.Security.Cryptography;
using System.Text;
using Blog.Core.Services;
using Blog.Web.Services;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Blog.Tests;

/// <summary>
/// The v1.1.1 code clean-up: one password hash, a schedule time inside the daylight-saving gap, reCAPTCHA
/// when Google cannot be reached, the import audit entries, and the dead files that must not come back.
/// </summary>
public class CodeCleanupTests
{
    private static string Root()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "Blog.slnx"))) dir = Path.GetDirectoryName(dir);
        return dir ?? throw new InvalidOperationException("repository root not found");
    }

    private static string Read(params string[] parts) => File.ReadAllText(Path.Combine([Root(), .. parts]));

    // ── Password hashing ────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void A_new_hash_uses_the_current_work_factor_and_verifies()
    {
        var hash = PasswordHasher.Hash("correct horse battery staple");
        Assert.StartsWith($"pbkdf2${PasswordHasher.Iterations}$", hash);
        Assert.True(PasswordHasher.Verify("correct horse battery staple", hash));
        Assert.False(PasswordHasher.Verify("correct horse battery stapler", hash));
        Assert.False(PasswordHasher.NeedsRehash(hash));
        Assert.NotEqual(hash, PasswordHasher.Hash("correct horse battery staple")); // salted
    }

    [Fact]
    public void A_hash_written_by_earlier_releases_still_verifies_and_asks_to_be_upgraded()
    {
        // Exactly what AuthService, AccountController and UsersController each wrote up to 1.1.0.
        var salt = RandomNumberGenerator.GetBytes(16);
        var key = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes("old-password"), salt, 100_000, HashAlgorithmName.SHA256, 32);
        var legacy = $"pbkdf2${Convert.ToBase64String(salt)}${Convert.ToBase64String(key)}";

        Assert.True(PasswordHasher.Verify("old-password", legacy));
        Assert.False(PasswordHasher.Verify("other", legacy));
        Assert.True(PasswordHasher.NeedsRehash(legacy));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("plain-text")]
    [InlineData("pbkdf2$not-base64$also-not")]
    [InlineData("pbkdf2$abc$AAAA$BBBB")]          // iteration count not a number
    [InlineData("pbkdf2$1$AAAAAAAAAAAAAAAAAAAAAA==$AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")]          // too few iterations
    [InlineData("pbkdf2$999999999$AAAAAAAAAAAAAAAAAAAAAA==$AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")]  // would spin for minutes
    public void A_malformed_or_hostile_stored_hash_never_verifies(string? stored)
    {
        Assert.False(PasswordHasher.Verify("anything", stored));
        Assert.False(PasswordHasher.NeedsRehash(stored));
    }

    [Fact]
    public void There_is_one_password_hash_implementation()
    {
        var hits = Directory.EnumerateFiles(Root(), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                     && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")
                     && !f.Contains($"{Path.DirectorySeparatorChar}Blog.Tests{Path.DirectorySeparatorChar}")
                     && !f.Contains($"{Path.DirectorySeparatorChar}tools{Path.DirectorySeparatorChar}"))
            .Where(f => File.ReadAllText(f).Contains("HashAlgorithmName.SHA256, 32"))
            .Select(Path.GetFileName)
            .ToList();
        Assert.Equal(["PasswordHasher.cs"], hits);
    }

    [Fact]
    public void Both_sign_in_paths_upgrade_a_legacy_hash()
    {
        Assert.Contains("_auth.UpgradeHashAsync(user, password)", Read("Blog.Web", "Controllers", "AccountController.cs"));
        Assert.Contains("await UpgradeHashAsync(user, password);", Read("Blog.Core", "Services", "AuthService.cs"));
    }

    [Fact]
    public void AuthService_is_registered_once()
    {
        var program = Read("Blog.Web", "Program.cs");
        var infra = Read("Blog.Infrastructure", "InfrastructureServiceExtensions.cs");
        Assert.DoesNotContain("AddScoped<AuthService>()", program);
        Assert.Contains("AddScoped<Blog.Core.Services.AuthService>()", infra);
    }

    // ── Daylight-saving gap ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void A_time_inside_the_spring_forward_gap_lands_just_past_it_instead_of_throwing()
    {
        // New York skipped 02:00–03:00 on 8 March 2026. 02:30 does not exist; read with the EST offset it is 07:30 UTC (03:30 EDT).
        var utc = TimeZoneHelper.FromDisplay(new DateTime(2026, 3, 8, 2, 30, 0), "America/New_York");
        Assert.Equal(new DateTime(2026, 3, 8, 7, 30, 0, DateTimeKind.Utc), utc);
        Assert.Equal(DateTimeKind.Utc, utc.Kind);
    }

    [Fact]
    public void Ordinary_and_repeated_times_convert_as_before()
    {
        Assert.Equal(new DateTime(2026, 3, 8, 6, 30, 0), TimeZoneHelper.FromDisplay(new DateTime(2026, 3, 8, 1, 30, 0), "America/New_York"));
        Assert.Equal(new DateTime(2026, 3, 8, 7, 30, 0), TimeZoneHelper.FromDisplay(new DateTime(2026, 3, 8, 3, 30, 0), "America/New_York"));
        // 01:30 on 1 November 2026 happens twice; .NET reads it as standard time (06:30 UTC).
        Assert.Equal(new DateTime(2026, 11, 1, 6, 30, 0), TimeZoneHelper.FromDisplay(new DateTime(2026, 11, 1, 1, 30, 0), "America/New_York"));
    }

    // ── reCAPTCHA ───────────────────────────────────────────────────────────────────────────────────

    private sealed class Handler(Func<HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(answer());
    }

    private static ReCaptchaService Captcha(Func<HttpResponseMessage> answer, string? whenUnavailable = null)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ReCaptcha:SecretKey"] = "test-secret",
            ["ReCaptcha:WhenUnavailable"] = whenUnavailable,
        }).Build();
        return new ReCaptchaService(new HttpClient(new Handler(answer)), config);
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode code = HttpStatusCode.OK) =>
        new(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    [Fact]
    public async Task Google_unreachable_allows_by_default_and_refuses_when_configured()
    {
        Func<HttpResponseMessage> down = () => throw new HttpRequestException("no route");
        Assert.True(await Captcha(down).ValidateAsync("token"));
        Assert.False(await Captcha(down, "Refuse").ValidateAsync("token"));
        Assert.True(await Captcha(() => Json("oops", HttpStatusCode.BadGateway)).ValidateAsync("token"));
        Assert.True(await Captcha(() => Json("<html>")).ValidateAsync("token"));
    }

    [Fact]
    public async Task A_token_Google_rejects_is_always_refused_and_a_good_one_passes()
    {
        Assert.False(await Captcha(() => Json("{\"success\":false,\"error-codes\":[\"invalid-input-response\"]}")).ValidateAsync("token"));
        Assert.True(await Captcha(() => Json("{\"success\":true}")).ValidateAsync("token"));
        Assert.False(await Captcha(() => Json("{\"success\":true}")).ValidateAsync(""));
    }

    [Fact]
    public void The_check_has_a_timeout() => Assert.True(ReCaptchaService.Timeout <= TimeSpan.FromSeconds(10));

    // ── Import audit ────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Undo_and_delete_of_an_import_each_log_their_own_action()
    {
        var src = Read("Blog.Web", "Controllers", "ImportController.cs");
        Assert.Contains("AuditActions.ImportUndone", src);
        Assert.Contains("AuditActions.ImportDeleted", src);
        var undo = src.IndexOf("public async Task<IActionResult> Undo(", StringComparison.Ordinal);
        var delete = src.IndexOf("public async Task<IActionResult> Delete(", StringComparison.Ordinal);
        Assert.DoesNotContain("ImportCancelled", src[undo..delete]);
    }

    // ── Dead code stays gone ────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("Blog.Infrastructure", "Migrations")]
    [InlineData("Blog.Web", "wwwroot", "lib", "bootstrap")]
    [InlineData("Blog.Web", "wwwroot", "lib", "jquery")]
    [InlineData("Blog.Web", "wwwroot", "lib", "jquery-validation")]
    [InlineData("Blog.Web", "wwwroot", "lib", "jquery-validation-unobtrusive")]
    [InlineData("Blog.Web", "Views", "Shared", "Components", "Sidebar")]
    public void Removed_folders_are_not_back(params string[] parts) =>
        Assert.False(Directory.Exists(Path.Combine([Root(), .. parts])), string.Join('/', parts) + " was removed as unused");

    [Theory]
    [InlineData("Blog.Web", "Views", "Shared", "_Layout.cshtml")]
    [InlineData("Blog.Web", "Views", "Shared", "_ValidationScriptsPartial.cshtml")]
    [InlineData("Blog.Web", "Views", "Account", "FirstRunSetup.cshtml")]
    [InlineData("Blog.Web", "wwwroot", "css", "theme-standard.css")]
    [InlineData("Blog.Web", "ViewComponents", "SidebarViewComponent.cs")]
    [InlineData("Blog.Web", "libman.json")]
    public void Removed_files_are_not_back(params string[] parts) =>
        Assert.False(File.Exists(Path.Combine([Root(), .. parts])), string.Join('/', parts) + " was removed as unused");

    [Fact]
    public void The_infrastructure_project_embeds_only_the_two_scripts_it_reads()
    {
        var csproj = Read("Blog.Infrastructure", "Blog.Infrastructure.csproj");
        Assert.DoesNotContain(@"Migrations\*.sql", csproj);
        Assert.Contains("Blog.Infrastructure.Init.sql", csproj);
        Assert.Contains("Blog.Infrastructure.ReferenceData.sql", csproj);
    }

    [Fact]
    public void No_dead_tenant_ternary_remains()
    {
        Assert.DoesNotContain("IsCloudMode ? ownerId : ownerId", Read("Blog.Web", "Controllers", "BlogController.cs"));
        Assert.DoesNotContain("PageViewMiddleware", Read("Blog.Web", "Program.cs"));
    }

    [Fact]
    public void Unreadable_settings_json_is_logged_not_swallowed()
    {
        var src = Read("Blog.Infrastructure", "Data", "Repositories", "SettingRepository.cs");
        Assert.Contains("catch (JsonException ex)", src);
        Assert.Contains("_log.LogError(ex,", src);
        Assert.DoesNotContain("SetManyAsync", src);
    }
}

using System.Net;
using System.Security.Claims;
using System.Text.RegularExpressions;
using Blog.Core.Domain;
using Blog.Core.Services;
using Blog.Web.Services;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;
using Xunit.Abstractions;

namespace Blog.Tests;

/// <summary>
/// The lower-severity findings of the 2026-11-29 security review: newsletter sign-up abuse and enumeration,
/// API paging, sign-in timing and disabled-account disclosure, script links, the last Admin, the Invite role,
/// comment moderation scope, Docker's sa login, the seven-day cookie, and raw HTML in content blocks.
/// </summary>
public class SecurityLowSeverityTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;
    private readonly ITestOutputHelper _out;

    public SecurityLowSeverityTests(WebApplicationFactory<Program> factory, ITestOutputHelper output)
    {
        _factory = factory;
        _out = output;
    }

    private static string Root()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "Blog.slnx"))) dir = Path.GetDirectoryName(dir);
        return dir ?? throw new InvalidOperationException("repository root not found");
    }

    private static string Read(params string[] parts) => File.ReadAllText(Path.Combine([Root(), .. parts]));

    // ── Newsletter sign-up ──────────────────────────────────────────────────────────────────────────

    [Fact]
    public void A_public_address_gets_five_sign_ups_in_ten_minutes_and_private_ones_are_never_limited()
    {
        var limit = new SignupLimit();
        var t = new DateTime(2026, 12, 13, 12, 0, 0, DateTimeKind.Utc);
        for (var i = 0; i < SignupLimit.PerAddress; i++) Assert.True(limit.AllowSubmission("203.0.113.9", t.AddSeconds(i)));
        Assert.False(limit.AllowSubmission("203.0.113.9", t.AddMinutes(1)));
        Assert.True(limit.AllowSubmission("203.0.113.10", t.AddMinutes(1)));              // another address is unaffected
        Assert.True(limit.AllowSubmission("203.0.113.9", t + SignupLimit.AddressWindow));  // the window passes
        for (var i = 0; i < 50; i++) Assert.True(limit.AllowSubmission("192.168.1.20", t));
        Assert.True(limit.AllowSubmission("127.0.0.1", t));
        Assert.True(limit.AllowSubmission(null, t));
    }

    [Fact]
    public void One_inbox_gets_at_most_three_confirmation_mails_a_day_whoever_asks()
    {
        var limit = new SignupLimit();
        var t = new DateTime(2026, 12, 13, 12, 0, 0, DateTimeKind.Utc);
        Assert.True(limit.AllowMail("Reader@Example.com", t));
        Assert.True(limit.AllowMail("reader@example.com ", t.AddMinutes(1)));
        Assert.True(limit.AllowMail("READER@example.com", t.AddMinutes(2)));
        Assert.False(limit.AllowMail("reader@example.com", t.AddHours(1)));
        Assert.True(limit.AllowMail("reader@example.com", t.AddHours(24).AddMinutes(1)));
        Assert.False(limit.AllowMail("", t));
    }

    [Fact]
    public void Every_sign_up_outcome_gives_the_same_reply()
    {
        var src = Read("Blog.Web", "Controllers", "NewsletterController.cs");
        Assert.DoesNotContain("\"You're already subscribed", src);
        Assert.DoesNotContain("a confirmation email was already sent.\"", src);
        Assert.Contains("limit.AllowSubmission(", src);
        Assert.Equal(3, Regex.Matches(src, @"limit\.AllowMail\(").Count);   // restart, still pending, new
        // The submission limit is checked before anything is looked up or sent.
        Assert.True(src.IndexOf("limit.AllowSubmission(", StringComparison.Ordinal) < src.IndexOf("_members.GetByEmailAsync(", StringComparison.Ordinal));
        Assert.Contains("AddSingleton<Blog.Core.Services.SignupLimit>()", Read("Blog.Web", "Program.cs"));
    }

    // ── API paging ──────────────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(0, 0, 1, 1, 0L)]
    [InlineData(-5, -20, 1, 1, 0L)]
    [InlineData(3, 20, 3, 20, 40L)]
    [InlineData(int.MaxValue, 100, int.MaxValue, 100, (int.MaxValue - 1L) * 100)]   // no int overflow
    public void Paging_values_are_always_safe_for_SQL(int page, int size, int wantPage, int wantSize, long wantOffset)
    {
        var (p, s, o) = Paging.Normalize(page, size);
        Assert.Equal((wantPage, wantSize, wantOffset), (p, s, o));
    }

    [Theory]
    [InlineData("/api/v1/posts?page=0&pageSize=0")]
    [InlineData("/api/v1/posts?page=-3&pageSize=-1")]
    [InlineData("/api/v1/posts?page=2147483647&pageSize=100")]
    public async Task The_public_posts_api_answers_odd_paging_without_an_error(string url)
    {
        if (!TestDatabase.Available(_factory)) { _out.WriteLine("Database unavailable; skipping."); return; }
        var response = await _factory.CreateClient().GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public void Every_paged_repository_query_goes_through_Paging()
    {
        foreach (var repo in new[] { "PostRepository.cs", "CommentRepository.cs", "MemberRepository.cs", "MediaRepository.cs" })
        {
            var src = Read("Blog.Infrastructure", "Data", "Repositories", repo);
            Assert.DoesNotMatch(@"\(\s*(filter\.)?[Pp]age\s*-\s*1\s*\)\s*\*", src);
            Assert.Contains("Paging.Normalize(", src);
            Assert.DoesNotContain("OFFSET {", src);
        }
    }

    // ── Sign-in ─────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void An_address_with_no_account_never_verifies_but_costs_a_full_check()
    {
        Assert.False(PasswordHasher.VerifyOrSpendEqualTime("anything", null));
        var hash = PasswordHasher.Hash("right");
        Assert.True(PasswordHasher.VerifyOrSpendEqualTime("right", hash));
        Assert.False(PasswordHasher.VerifyOrSpendEqualTime("wrong", hash));

        // The no-account path does real PBKDF2 work: at least a third of a real check's time (generous for CI noise).
        PasswordHasher.VerifyOrSpendEqualTime("warm", null);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        PasswordHasher.VerifyOrSpendEqualTime("x", hash);
        var real = sw.Elapsed; sw.Restart();
        PasswordHasher.VerifyOrSpendEqualTime("x", null);
        var none = sw.Elapsed;
        Assert.True(none.TotalMilliseconds * 3 >= real.TotalMilliseconds, $"no-account {none.TotalMilliseconds} ms vs account {real.TotalMilliseconds} ms");
    }

    [Fact]
    public void A_disabled_account_is_named_only_after_the_correct_password()
    {
        var auth = Read("Blog.Core", "Services", "AuthService.cs");
        Assert.True(auth.IndexOf("VerifyOrSpendEqualTime(", StringComparison.Ordinal) < auth.IndexOf("Account is disabled", StringComparison.Ordinal));
        var account = Read("Blog.Web", "Controllers", "AccountController.cs");
        Assert.True(account.IndexOf("VerifyOrSpendEqualTime(password", StringComparison.Ordinal) < account.IndexOf("This account is disabled", StringComparison.Ordinal));
    }

    // ── Script links ────────────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("https://example.com/me", "https://example.com/me")]
    [InlineData("http://example.com", "http://example.com/")]
    [InlineData("example.com/about", "https://example.com/about")]
    [InlineData("  https://example.com  ", "https://example.com/")]
    [InlineData("javascript:alert(1)", null)]
    [InlineData("JavaScript:alert(1)", null)]
    [InlineData("java\tscript:alert(1)", null)]
    [InlineData("data:text/html,<script>alert(1)</script>", null)]
    [InlineData("vbscript:msgbox", null)]
    [InlineData("//evil.example", null)]
    [InlineData("ftp://example.com", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Only_web_addresses_become_links(string? input, string? expected) =>
        Assert.Equal(expected, SafeUrl.HttpOrNull(input));

    [Theory]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("data:text/html,x", false)]
    [InlineData("//evil.example/path", false)]
    [InlineData("/\\evil.example", false)]
    [InlineData("/eyefinity-ehr-review", true)]
    [InlineData("https://vendor.example", true)]
    public void Roundup_call_to_action_links_are_on_site_paths_or_web_addresses(string cta, bool shown) =>
        Assert.Equal(shown, new RoundupEntry { CtaUrl = cta }.HasCta);

    [Fact]
    public void A_roundup_website_that_is_not_a_web_address_is_not_linked()
    {
        Assert.False(new RoundupEntry { Website = "javascript:alert(1)" }.HasWebsite);
        Assert.True(new RoundupEntry { Website = "https://www.vendor.example" }.HasWebsite);
    }

    [Fact]
    public void Profile_links_are_checked_on_save_and_on_the_author_page()
    {
        Assert.Contains("SafeUrl.IsEmptyOrHttp(website)", Read("Blog.Web", "Controllers", "AccountController.cs"));
        Assert.Contains("SafeUrl.IsEmptyOrHttp(req.Website)", Read("Blog.Web", "Controllers", "Api", "MiscApiController.cs"));
        var author = Read("Blog.Web", "Views", "Blog", "Author.cshtml");
        Assert.DoesNotContain("href=\"@author.", author);
        Assert.Contains("SafeUrl.HttpOrNull", author);
    }

    // ── The last Admin and the Invite role ──────────────────────────────────────────────────────────

    private static User U(string role, bool active = true) => new() { Id = Guid.NewGuid(), Role = role, IsActive = active, Email = role + "@x" };

    [Fact]
    public void The_only_active_Admin_cannot_be_demoted_disabled_or_deleted()
    {
        var admin = U("Admin");
        var author = U("Author");
        var disabledAdmin = U("Admin", active: false);
        var all = new[] { admin, author, disabledAdmin };

        Assert.True(LastAdminGuard.WouldRemoveLastAdmin(admin, all, newRole: "Author"));
        Assert.True(LastAdminGuard.WouldRemoveLastAdmin(admin, all, newActive: false));
        Assert.True(LastAdminGuard.WouldRemoveLastAdmin(admin, all, deleting: true));
        Assert.False(LastAdminGuard.WouldRemoveLastAdmin(admin, all, newRole: "admin"));     // same role, any case
        Assert.False(LastAdminGuard.WouldRemoveLastAdmin(author, all, deleting: true));
        Assert.False(LastAdminGuard.WouldRemoveLastAdmin(disabledAdmin, all, deleting: true));

        var second = U("Admin");
        Assert.False(LastAdminGuard.WouldRemoveLastAdmin(admin, [.. all, second], newRole: "Author"));
    }

    [Fact]
    public void Users_screen_applies_the_guard_and_Invite_takes_only_a_real_role()
    {
        var src = Read("Blog.Web", "Controllers", "UsersController.cs");
        Assert.Contains("WouldRemoveLastAdmin(user, await _users.GetAllUsersAsync(), newRole: roleName)", src);
        Assert.Contains("WouldRemoveLastAdmin(user, await _users.GetAllUsersAsync(), newActive: !user.IsActive)", src);
        Assert.Contains("WouldRemoveLastAdmin(targetUser, await _users.GetAllUsersAsync(), deleting: true)", src);
        var invite = src[src.IndexOf("public async Task<IActionResult> Invite(", StringComparison.Ordinal)..src.IndexOf("[HttpPost(\"update-role\")]", StringComparison.Ordinal)];
        Assert.True(invite.IndexOf("_roles.GetByNameAsync(", StringComparison.Ordinal) < invite.IndexOf("_users.CreateAsync(", StringComparison.Ordinal));
        Assert.Contains("roleName = inviteRole.Name;", invite);
    }

    // ── Comment moderation scope ────────────────────────────────────────────────────────────────────

    private static ClaimsPrincipal Caller(string role, Guid id) =>
        new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, id.ToString()), new Claim(ClaimTypes.Role, role)], "test"));

    [Fact]
    public void Authors_moderate_their_own_posts_comments_and_Editors_and_Admins_all()
    {
        var id = Guid.NewGuid();
        Assert.Equal(id, CommentScope.AuthorFor(Caller("Author", id)));
        Assert.Null(CommentScope.AuthorFor(Caller("Editor", id)));
        Assert.Null(CommentScope.AuthorFor(Caller("Admin", id)));
        Assert.Equal(Guid.Empty, CommentScope.AuthorFor(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, "Author")], "test"))));
    }

    [Fact]
    public void Every_comment_action_checks_the_scope()
    {
        var src = Read("Blog.Web", "Controllers", "CommentsController.cs");
        Assert.Contains("PostAuthorId = Blog.Web.Services.CommentScope.AuthorFor(User)", src);
        foreach (var action in new[] { "Approve(Guid id)", "Pending(Guid id)", "Delete(Guid id)", "Spam(Guid id)", "Reply(Guid id, string content)" })
        {
            var start = src.IndexOf("public async Task<IActionResult> " + action, StringComparison.Ordinal);
            Assert.True(start > 0, action);
            var body = src[start..Math.Min(src.Length, start + 400)];
            Assert.Contains("InScopeAsync(id)", body);
        }
        Assert.Contains("CommentScope.AllowsAsync(User, comment, _posts)) { skipped++; continue; }", src);
        Assert.Equal(2, Regex.Matches(Read("Blog.Web", "Controllers", "Api", "MiscApiController.cs"), @"CommentScope\.AllowsAsync\(User, comment, _posts\)").Count);
    }

    // ── Docker, cookie, blocks ──────────────────────────────────────────────────────────────────────

    [Fact]
    public void Docker_runs_the_app_under_its_own_login_never_sa()
    {
        var compose = Read("docker-compose.yml");
        var app = compose[compose.IndexOf("\n  app:", StringComparison.Ordinal)..];
        Assert.DoesNotContain("User Id=sa", compose);
        Assert.Contains("User Id=inkwell_app;Password=${MSSQL_APP_PASSWORD:?", app);
        Assert.Contains("CREATE LOGIN [inkwell_app]", compose);
        Assert.Contains("ALTER LOGIN [inkwell_app] WITH PASSWORD", compose);   // a changed password is applied on the next up
        Assert.Contains("ALTER ROLE db_owner ADD MEMBER [inkwell_app]", compose);
        Assert.DoesNotContain("sysadmin", compose);
        Assert.Contains("MSSQL_APP_PASSWORD=", Read(".env.example"));
        Assert.Contains("MSSQL_APP_PASSWORD=", Read(".github", "workflows", "docker.yml"));
    }

    [Fact]
    public void A_Desk_sign_in_lasts_as_long_as_the_cookie_options_say()
    {
        var src = Read("Blog.Web", "Services", "UserSignInService.cs");
        Assert.DoesNotContain("ExpiresUtc =", src);
        Assert.Contains("options.ExpireTimeSpan = TimeSpan.FromHours(8);", Read("Blog.Web", "Program.cs"));
    }

    [Theory]
    [InlineData("_AnswerCapsule.cshtml")]
    [InlineData("_KeyFacts.cshtml")]
    [InlineData("_HowTo.cshtml")]
    [InlineData("_Roundup_Entry.cshtml")]
    [InlineData("_Roundup_Picks.cshtml")]
    [InlineData("_Roundup_Table.cshtml")]
    [InlineData("_Roundup_Sources.cshtml")]
    public void Content_blocks_never_print_raw_HTML(string partial) =>
        Assert.DoesNotContain("Html.Raw", Read("Blog.Web", "Views", "Blog", partial));
}

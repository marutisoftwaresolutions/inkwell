using Blog.Web.Services.Security;
using Xunit;

namespace Blog.Tests;

/// <summary>
/// Faults found by the security review of 2026-11-29, each held by a test here or beside the code it
/// concerns (SetupWizardGuardTests, EmailLinkOriginTests, DockerDeploymentTests, TwoFactorTests).
/// </summary>
public class SecurityReviewFixesTests
{
    private static string Source(params string[] parts) =>
        File.ReadAllText(Path.Combine(new[] { ListingHeadingSourceTests.RepoRoot() }.Concat(parts).ToArray()));

    // ── Proxy headers never yield an address that is always on the allowlist ──────────────────

    [Theory]
    // One proxy: the last entry is the one it wrote. Whatever stands before it came with the request.
    [InlineData(null, "198.51.100.7", 1, "198.51.100.7")]
    [InlineData(null, "1.2.3.4, 198.51.100.7", 1, "198.51.100.7")]                 // "1.2.3.4" is the visitor's own invention
    [InlineData(null, "127.0.0.1, 198.51.100.7", 1, "198.51.100.7")]               // so is a claim to be the server itself
    [InlineData(null, "2001:db8::1", 1, "2001:db8::1")]
    // Two proxies (a CDN, then a local proxy): the visitor is the second entry from the end.
    [InlineData(null, "198.51.100.7, 203.0.113.50", 2, "198.51.100.7")]
    [InlineData(null, "1.2.3.4, 198.51.100.7, 203.0.113.50", 2, "198.51.100.7")]
    [InlineData(null, "198.51.100.7, 203.0.113.50, 203.0.113.60", 3, "198.51.100.7")]
    // Fewer entries than proxies: the request did not come through them all, so the header proves nothing.
    [InlineData(null, "198.51.100.7", 2, null)]
    [InlineData("203.0.113.9", "198.51.100.7", 3, null)]
    // Loopback, private and link-local addresses are always allowlisted, so a header may never supply one:
    // the request is then judged by the address it really came from.
    [InlineData(null, "127.0.0.1", 1, null)]
    [InlineData(null, "198.51.100.7, 10.0.0.5", 1, null)]
    [InlineData(null, "192.168.1.20", 1, null)]
    [InlineData(null, "::1", 1, null)]
    [InlineData(null, "169.254.10.10", 1, null)]
    [InlineData("127.0.0.1", null, 1, null)]
    [InlineData("::ffff:127.0.0.1", null, 1, null)]
    // CF-Connecting-IP counts only when there is no X-Forwarded-For: a proxy that is not Cloudflare passes a
    // visitor's own copy of it straight through, and Cloudflare always sends X-Forwarded-For as well.
    [InlineData("203.0.113.9", null, 1, "203.0.113.9")]
    [InlineData("203.0.113.9", "198.51.100.7", 1, "198.51.100.7")]
    [InlineData("1.2.3.4", "10.0.0.1", 1, null)]
    // Nonsense is ignored, and a number outside 1 to 5 is brought inside it.
    [InlineData("not-an-address", "also not", 1, null)]
    [InlineData("", "", 1, null)]
    [InlineData(null, "198.51.100.7", 0, "198.51.100.7")]
    [InlineData(null, "198.51.100.7", -3, "198.51.100.7")]
    public void The_visitors_address_is_the_entry_the_outermost_trusted_proxy_wrote(string? cloudflare, string? forwardedFor, int proxies, string? expected) =>
        Assert.Equal(expected, IpFirewallService.ForwardedAddress(cloudflare, forwardedFor, proxies));

    [Fact]
    public void The_number_of_proxies_is_a_setting_with_a_safe_default_and_bounds()
    {
        Assert.Equal(1, new Blog.Core.Domain.UserSettings().FirewallProxyHops);
        Assert.Equal(1, FirewallOptions.From(new Blog.Core.Domain.UserSettings { FirewallProxyHops = 0 }).ProxyHops);
        Assert.Equal(5, FirewallOptions.From(new Blog.Core.Domain.UserSettings { FirewallProxyHops = 99 }).ProxyHops);
        Assert.Equal(2, FirewallOptions.From(new Blog.Core.Domain.UserSettings { FirewallProxyHops = 2 }).ProxyHops);
        Assert.Equal(1, FirewallOptions.Inert.ProxyHops);

        var controller = Source("Blog.Web", "Controllers", "SecurityController.cs");
        Assert.Contains("settings.FirewallProxyHops               = Math.Clamp(proxyHops,", controller);
        Assert.Equal(2, controller.Split("settings.FirewallProxyHops,").Length - 1);   // in the audit entry's before and after
        var view = Source("Blog.Web", "Views", "Security", "Index.cshtml");
        Assert.Contains("name=\"proxyHops\"", view);
        Assert.Contains("<label for=\"proxyHops\"", view);
        Assert.True(File.Exists(Path.Combine(ListingHeadingSourceTests.RepoRoot(), "DBScripts", "2026-11-29_add-firewall-proxy-hops-to-usersettings.sql")));
    }

    [Fact]
    public void The_firewall_reads_proxy_headers_through_that_one_function()
    {
        var service = Source("Blog.Web", "Services", "Security", "IpFirewallService.cs");
        var resolve = service[service.IndexOf("public string ResolveClientIp(HttpContext ctx)", StringComparison.Ordinal)..];
        resolve = resolve[..resolve.IndexOf("catch", StringComparison.Ordinal)];
        Assert.Contains("TrustProxyHeaders == true", resolve);
        Assert.Contains("ForwardedAddress(", resolve);
        Assert.Contains("_snapshot.Options.ProxyHops", resolve);
        Assert.DoesNotContain("Split(',')", resolve);   // no second, unchecked reading of the header
    }

    // ── A wrong second-factor code counts against the account ────────────────────────────────

    [Fact]
    public void A_correct_password_alone_never_clears_the_count_of_wrong_attempts()
    {
        var desk = Source("Blog.Web", "Controllers", "AccountController.cs");
        var login = desk[desk.IndexOf("public async Task<IActionResult> Login(string email", StringComparison.Ordinal)..];
        login = login[..login.IndexOf("// ── Register", StringComparison.Ordinal)];
        var ticket = login.IndexOf("Redirect(\"/account/two-factor\")", StringComparison.Ordinal);
        var clear = login.IndexOf("throttle.Clear(email)", StringComparison.Ordinal);
        Assert.True(ticket > 0 && clear > ticket, "The Desk sign-in clears the wrong-attempt count before the second factor has been passed.");
        Assert.Equal(clear, login.LastIndexOf("throttle.Clear(email)", StringComparison.Ordinal));

        var api = Source("Blog.Web", "Controllers", "Api", "AuthApiController.cs");
        var apiLogin = api[api.IndexOf("public async Task<IActionResult> Login(", StringComparison.Ordinal)..];
        var verify = apiLogin.IndexOf("_twoFactor.VerifyAsync(", StringComparison.Ordinal);
        var apiClear = apiLogin.IndexOf("throttle.Clear(req.Email)", StringComparison.Ordinal);
        Assert.True(verify > 0 && apiClear > verify, "The API sign-in clears the wrong-attempt count before the second factor has been passed.");
        Assert.Contains("if (!exempt) throttle.RecordFailure(req.Email, DateTime.UtcNow);", apiLogin[verify..apiClear]);

        var twoFactor = Source("Blog.Web", "Controllers", "TwoFactorController.cs");
        Assert.Contains("throttle.LockedFor(user.Email, DateTime.UtcNow)", twoFactor);
        Assert.Contains("if (!exempt) throttle.RecordFailure(user.Email, DateTime.UtcNow);", twoFactor);
        Assert.Contains("throttle.Clear(user.Email);", twoFactor);
    }

    // ── Pictures named in an imported file cannot make the server call its own network ───────

    [Fact]
    public void The_importer_downloads_pictures_through_the_handler_that_refuses_private_addresses()
    {
        var program = Source("Blog.Web", "Program.cs");
        var registration = program[program.IndexOf("AddHttpClient<Blog.Web.Services.Import.ImageImportService>", StringComparison.Ordinal)..];
        registration = registration[..registration.IndexOf("builder.Services.AddScoped<Blog.Web.Services.Import.ImportProcessor>", StringComparison.Ordinal)];
        Assert.Contains(".ConfigurePrimaryHttpMessageHandler(() => Blog.Web.Services.PublicNetwork.Handler())", registration);

        // That handler is the one that never follows a redirect and checks the address at the socket.
        var handler = Source("Blog.Web", "Services", "PublicNetwork.cs");
        Assert.Contains("AllowAutoRedirect = false", handler);
        Assert.Contains("ConnectCallback", handler);

        var images = Source("Blog.Web", "Services", "Import", "ImageImportService.cs");
        Assert.Contains("if (entry.Length > MaxArchiveImageBytes) return null;", images);
        Assert.True(images.IndexOf("entry.Length > MaxArchiveImageBytes", StringComparison.Ordinal) < images.IndexOf("await es.CopyToAsync(ms)", StringComparison.Ordinal));
    }
}

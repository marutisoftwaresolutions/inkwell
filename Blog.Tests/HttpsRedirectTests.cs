using System.Net;
using Blog.Core.Services;
using Blog.Web.Middleware;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace Blog.Tests;

/// <summary>
/// <c>Security:HttpsRedirect</c> sends plain HTTP to HTTPS on the same host (E2E + VAPT pass, 2026-12-13). Off by default,
/// never for health probes, Let's Encrypt challenges or loopback, and never beside the CanonicalHost redirect.
/// </summary>
public class HttpsRedirectTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;
    public HttpsRedirectTests(WebApplicationFactory<Program> factory) => _factory = factory;

    private static string Read(params string[] parts)
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "Blog.slnx"))) dir = Path.GetDirectoryName(dir);
        return File.ReadAllText(Path.Combine([dir!, .. parts]));
    }

    // ── The rule ──────────────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("GET", "/a-post", "?page=2", null, "https://blog.example/a-post?page=2", 301)]
    [InlineData("HEAD", "/", "", 443, "https://blog.example/", 301)]
    [InlineData("POST", "/account/login", "", null, "https://blog.example/account/login", 308)]   // keeps the method and body
    [InlineData("GET", "/x", "", 8443, "https://blog.example:8443/x", 301)]
    public void Plain_http_goes_to_the_same_address_on_https(string method, string path, string query, int? port, string location, int status)
    {
        var r = HttpsRedirectRules.Redirect(false, method, "blog.example", "", path, query, port);
        Assert.NotNull(r);
        Assert.Equal(location, r!.Value.Location);
        Assert.Equal(status, r.Value.Status);
    }

    [Fact]
    public void The_path_base_is_kept() =>
        Assert.Equal("https://blog.example/blog/x", HttpsRedirectRules.Redirect(false, "GET", "blog.example", "/blog", "/x", "", null)!.Value.Location);

    [Theory]
    [InlineData(true, "blog.example", "/a-post")]                                   // already https
    [InlineData(false, "blog.example", "/health/live")]                             // container and uptime probes
    [InlineData(false, "blog.example", "/health/ready")]
    [InlineData(false, "blog.example", "/.well-known/acme-challenge/token123")]     // Let's Encrypt HTTP validation
    [InlineData(false, "localhost", "/")]
    [InlineData(false, "app.localhost", "/")]
    [InlineData(false, "127.0.0.1", "/")]
    [InlineData(false, "[::1]", "/")]
    [InlineData(false, "", "/")]
    public void Exempt_requests_are_served_as_they_are(bool isHttps, string host, string path) =>
        Assert.Null(HttpsRedirectRules.Redirect(isHttps, "GET", host, "", path, "", null));

    [Fact]
    public void Lookalike_paths_and_hosts_are_not_exempt()
    {
        Assert.NotNull(HttpsRedirectRules.Redirect(false, "GET", "blog.example", "", "/healthy-eating", "", null));
        Assert.NotNull(HttpsRedirectRules.Redirect(false, "GET", "blog.example", "", "/.well-known/security.txt", "", null));
        Assert.NotNull(HttpsRedirectRules.Redirect(false, "GET", "localhost.evil.example", "", "/", "", null));
        Assert.NotNull(HttpsRedirectRules.Redirect(false, "GET", "10.0.0.5", "", "/", "", null));
    }

    [Theory]
    [InlineData("www.example.com", false, true)]
    [InlineData("www.example.com", true, false)]   // Development never runs the canonical redirect
    [InlineData("", false, false)]
    [InlineData(null, false, false)]
    public void The_canonical_redirect_is_recognised(string? canonicalHost, bool development, bool active) =>
        Assert.Equal(active, HttpsRedirectMiddleware.CanonicalRedirectActive(canonicalHost, development));

    // ── Wiring ────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void It_runs_after_the_firewall_and_the_security_headers_and_only_when_switched_on()
    {
        var program = Read("Blog.Web", "Program.cs");
        var firewall = program.IndexOf("app.UseIpFirewall();", StringComparison.Ordinal);
        var headers = program.IndexOf("app.UseMiddleware<Blog.Web.Middleware.SecurityHeadersMiddleware>();", StringComparison.Ordinal);
        var redirect = program.IndexOf("app.UseMiddleware<Blog.Web.Middleware.HttpsRedirectMiddleware>();", StringComparison.Ordinal);
        Assert.True(firewall > 0 && headers > firewall && redirect > headers);
        var guard = program[(redirect - 400)..redirect];
        Assert.Contains("HttpsRedirectMiddleware.Enabled(app.Configuration)", guard);
        Assert.Contains("!Blog.Web.Middleware.HttpsRedirectMiddleware.CanonicalRedirectActive(", guard);
        Assert.Contains("\"HttpsRedirect\": false", Read("Blog.Web", "appsettings.example.json"));
    }

    // ── The running app (no database needed: the redirect answers before anything reads it) ──────

    private static HttpClient Client(WebApplicationFactory<Program> f, string baseAddress) =>
        f.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, BaseAddress = new Uri(baseAddress) });

    [Fact]
    public async Task Switched_on_plain_http_is_redirected_and_the_exemptions_hold()
    {
        using var on = _factory.WithWebHostBuilder(b => b.UseSetting("Security:HttpsRedirect", "true"));
        var http = Client(on, "http://inkwell.test");

        var get = await http.GetAsync("/some-post?x=1");
        Assert.Equal(HttpStatusCode.MovedPermanently, get.StatusCode);
        Assert.Equal("https://inkwell.test/some-post?x=1", get.Headers.Location!.ToString());
        Assert.Equal("nosniff", string.Join("", get.Headers.GetValues("X-Content-Type-Options")));   // carries the security headers

        var post = await http.PostAsync("/account/login", new FormUrlEncodedContent(new Dictionary<string, string>()));
        Assert.Equal(HttpStatusCode.PermanentRedirect, post.StatusCode);

        var health = await http.GetAsync("/health/live");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);

        var local = await Client(on, "http://localhost").GetAsync("/health/live");
        Assert.Equal(HttpStatusCode.OK, local.StatusCode);
        var localPage = await Client(on, "http://localhost").GetAsync("/some-post");
        Assert.False(localPage.Headers.Location?.ToString().StartsWith("https://") == true);

        var https = await Client(on, "https://inkwell.test").GetAsync("/some-post");
        Assert.False(https.Headers.Location?.ToString().StartsWith("https://inkwell.test/some-post") == true);
    }

    [Fact]
    public async Task Off_by_default()
    {
        var res = await Client(_factory, "http://inkwell.test").GetAsync("/some-post");
        Assert.False(res.Headers.Location?.ToString().StartsWith("https://") == true);
    }
}

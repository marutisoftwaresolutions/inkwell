using System.Collections.Concurrent;
using System.Net;
using System.Text.RegularExpressions;
using Blog.Core.Interfaces;
using Blog.Core.Services;
using Dapper;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;
using Xunit.Abstractions;

namespace Blog.Tests;

/// <summary>
/// An emailed link is built on an address the site has been told is its own, never on the Host header
/// of the request that asked for it. Until 2026-11-29 a site with no <c>CanonicalHost</c> used the
/// header, so a forged "forgot password" request made the site mail the account's owner a genuine
/// reset token on a domain of the sender's choosing.
/// </summary>
public class TrustedOriginTests
{
    [Theory]
    // CanonicalHost wins outside Development, always https, whatever the request claims.
    [InlineData(false, "www.example.com", "*", "http", "evil.example", "https://www.example.com")]
    [InlineData(false, "https://www.example.com/", null, "http", "evil.example", "https://www.example.com")]
    // AllowedHosts names the hosts: the framework has already refused any other, so the request's host is safe.
    [InlineData(false, null, "example.com;www.example.com", "https", "www.example.com", "https://www.example.com")]
    [InlineData(false, "", "*.example.com", "https", "blog.example.com", "https://blog.example.com")]
    // Development: the developer's own machine.
    [InlineData(true, null, "*", "http", "localhost:5099", "http://localhost:5099")]
    [InlineData(true, "www.example.com", "*", "http", "localhost:5099", "http://localhost:5099")]
    // Nothing vouches for the host: no link.
    [InlineData(false, null, "*", "https", "evil.example", null)]
    [InlineData(false, "", null, "https", "www.example.com", null)]
    [InlineData(false, " ", "example.com;*", "https", "www.example.com", null)]
    [InlineData(false, null, "example.com", "https", "", null)]
    public void A_link_is_built_only_on_an_address_something_has_vouched_for(bool dev, string? canonical, string? allowed, string scheme, string host, string? expected) =>
        Assert.Equal(expected, TrustedOrigin.Resolve(dev, canonical, allowed, scheme, host));

    [Fact]
    public void The_operator_is_told_when_no_address_is_set_and_only_then()
    {
        Assert.Null(TrustedOrigin.Problem(true, null, "*"));
        Assert.Null(TrustedOrigin.Problem(false, "www.example.com", "*"));
        Assert.Null(TrustedOrigin.Problem(false, null, "www.example.com"));
        var problem = TrustedOrigin.Problem(false, null, "*");
        Assert.NotNull(problem);
        Assert.Contains("CanonicalHost", problem);
        Assert.Contains("AllowedHosts", problem);
        Assert.Contains("password reset", problem);
    }

    [Fact]
    public void No_code_that_sends_mail_builds_a_link_from_the_request_host()
    {
        var root = ListingHeadingSourceTests.RepoRoot();
        var offenders = new List<string>();
        foreach (var path in Directory.EnumerateFiles(Path.Combine(root, "Blog.Web"), "*.cs", SearchOption.AllDirectories))
        {
            if (path.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar) || path.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar)) continue;
            var source = File.ReadAllText(path);
            // Files that hand a message to the mailer for a request nobody has signed in for.
            var sendsMail = source.Contains("_email.SendAsync(") || source.Contains("_email.SendMessageAsync(");
            // The one exception: NewsletterService.SiteUrl, whose callers are all Admin-only Desk actions (checked below).
            if (!sendsMail || path.EndsWith("NewsletterService.cs")) continue;
            if (Regex.IsMatch(source, @"\{(?:http\.|context\.|HttpContext\.)?Request\.Scheme\}://\{(?:http\.|context\.|HttpContext\.)?Request\.Host"))
                offenders.Add(Path.GetFileName(path));
        }
        Assert.True(offenders.Count == 0, "These files send mail and build an address from the request's Host header; use SiteOrigin.For(...) instead: " + string.Join(", ", offenders));

        // Every caller of the exception sits in a controller that only an Admin can reach.
        var callers = Directory.EnumerateFiles(Path.Combine(root, "Blog.Web"), "*.cs", SearchOption.AllDirectories)
            .Where(p => !p.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar) && !p.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar))
            .Where(p => File.ReadAllText(p).Contains(".SiteUrl(HttpContext)")).ToList();
        Assert.NotEmpty(callers);
        foreach (var caller in callers)
            Assert.True(File.ReadAllText(caller).Contains("[Authorize(Policy = \"AdminOnly\")]"), Path.GetFileName(caller) + " calls NewsletterService.SiteUrl but is not Admin-only.");

        var program = File.ReadAllText(Path.Combine(root, "Blog.Web", "Program.cs"));
        Assert.Contains("TrustedOrigin.Problem(", program);
        Assert.Contains("\"CanonicalHost\"", File.ReadAllText(Path.Combine(root, "Blog.Web", "appsettings.example.json")));
    }
}

/// <summary>The same rule on the running app, as a production site with no address configured, and with one.</summary>
public class EmailLinkOriginFlowTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;
    private readonly ITestOutputHelper _out;

    public EmailLinkOriginFlowTests(WebApplicationFactory<Program> factory, ITestOutputHelper output)
    {
        _factory = factory;
        _out = output;
    }

    private sealed class RecordingEmail : IEmailService
    {
        public ConcurrentQueue<(string To, string Body)> Sent { get; } = new();
        public bool IsConfigured => true;
        public Task SendAsync(string toEmail, string toName, string subject, string htmlBody) { Sent.Enqueue((toEmail, htmlBody)); return Task.CompletedTask; }
        public Task<EmailSendResult> SendMessageAsync(EmailMessage message, CancellationToken ct = default) { Sent.Enqueue((message.ToEmail, message.Html)); return Task.FromResult(EmailSendResult.Ok); }
    }

    private (WebApplicationFactory<Program> App, RecordingEmail Mail) Production(string allowedHosts)
    {
        var mail = new RecordingEmail();
        var app = _factory.WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Production");
            b.UseSetting("CanonicalHost", "");
            b.UseSetting("AllowedHosts", allowedHosts);
            b.ConfigureTestServices(s => { s.RemoveAll<IEmailService>(); s.AddSingleton<IEmailService>(mail); });
        });
        return (app, mail);
    }

    [Fact]
    public async Task A_production_site_with_no_address_sends_no_reset_link_and_says_reset_is_unavailable()
    {
        if (!TestDatabase.Available(_factory)) { _out.WriteLine("Database unavailable; skipping."); return; }
        var cs = _factory.Services.GetRequiredService<IConfiguration>().GetConnectionString("DefaultConnection")!;
        var (app, mail) = Production("*");

        var userId = Guid.NewGuid();
        var address = $"zz-origin-{userId:N}@example.invalid";
        await using var conn = new SqlConnection(cs);
        try
        {
            await conn.ExecuteAsync(@"INSERT INTO Users (Id, Email, Username, DisplayName, PasswordHash, Role, IsActive, UpdatedAt)
                                      VALUES (@userId, @address, @address, N'Origin check', N'x', 'Author', 1, SYSUTCDATETIME())", new { userId, address });

            var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
            var page = await client.GetAsync("/account/forgot-password");
            var html = await page.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
            Assert.Contains("Password reset by email is not configured on this site", html);

            // The forged request the fix is about: a real account, a Host header of the sender's choosing.
            var signIn = await (await client.GetAsync("/account/login")).Content.ReadAsStringAsync();
            var token = Regex.Match(signIn, "name=\"__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)\"").Groups[1].Value;
            var request = new HttpRequestMessage(HttpMethod.Post, "/account/forgot-password")
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["__RequestVerificationToken"] = token, ["email"] = address }),
            };
            request.Headers.Host = "evil.example";
            await client.SendAsync(request);

            Assert.Empty(mail.Sent);
            Assert.Equal(0, await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM PasswordResetTokens WHERE UserId = @userId", new { userId }));
            Assert.Contains(app.Services.GetRequiredService<Blog.Web.Services.StartupWarnings>().All, w => w.Contains("CanonicalHost"));
        }
        finally
        {
            await conn.ExecuteAsync("DELETE FROM PasswordResetTokens WHERE UserId = @userId; DELETE FROM AuditLogs WHERE EntityId = @id; DELETE FROM Users WHERE Id = @userId;", new { userId, id = userId.ToString() });
        }
    }

    [Fact]
    public async Task With_the_hosts_named_the_link_uses_the_real_host_and_a_forged_host_is_refused()
    {
        if (!TestDatabase.Available(_factory)) { _out.WriteLine("Database unavailable; skipping."); return; }
        var cs = _factory.Services.GetRequiredService<IConfiguration>().GetConnectionString("DefaultConnection")!;
        var (app, mail) = Production("localhost");

        var userId = Guid.NewGuid();
        var address = $"zz-origin-{userId:N}@example.invalid";
        await using var conn = new SqlConnection(cs);
        try
        {
            await conn.ExecuteAsync(@"INSERT INTO Users (Id, Email, Username, DisplayName, PasswordHash, Role, IsActive, UpdatedAt)
                                      VALUES (@userId, @address, @address, N'Origin check', N'x', 'Author', 1, SYSUTCDATETIME())", new { userId, address });

            var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
            var form = await (await client.GetAsync("/account/forgot-password")).Content.ReadAsStringAsync();
            var token = Regex.Match(form, "name=\"__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)\"").Groups[1].Value;
            Assert.False(string.IsNullOrEmpty(token), "With the hosts named, the reset form is offered.");

            HttpRequestMessage Forgot(string? host)
            {
                var r = new HttpRequestMessage(HttpMethod.Post, "/account/forgot-password")
                {
                    Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["__RequestVerificationToken"] = token, ["email"] = address }),
                };
                if (host is not null) r.Headers.Host = host;
                return r;
            }

            var forged = await client.SendAsync(Forgot("evil.example"));
            Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);   // refused by host filtering before any controller
            Assert.Empty(mail.Sent);

            var genuine = await client.SendAsync(Forgot(null));
            Assert.Equal(HttpStatusCode.OK, genuine.StatusCode);
            var sent = Assert.Single(mail.Sent);
            Assert.Equal(address, sent.To);
            Assert.Contains("://localhost/account/reset-password?token=", sent.Body);
            Assert.DoesNotContain("evil.example", sent.Body);
        }
        finally
        {
            await conn.ExecuteAsync("DELETE FROM PasswordResetTokens WHERE UserId = @userId; DELETE FROM AuditLogs WHERE EntityId = @id; DELETE FROM Users WHERE Id = @userId;", new { userId, id = userId.ToString() });
        }
    }
}

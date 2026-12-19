using System.Net;
using System.Text.RegularExpressions;
using Dapper;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;

namespace Blog.Tests;

/// <summary>
/// The setup wizard is closed once a site is installed, for the actions that do the work as well as
/// the pages that show it. Until 2026-11-29 only the pages checked: the three POST actions did not, so
/// on a live site anyone could post a site name, an email and a password of their choosing and then
/// "launch", which created an active Admin account. The wizard keeps its state in a cookie the
/// visitor holds and the anti-forgery token it asks for is given to any visitor by the sign-in page,
/// so nothing else stood in the way.
/// </summary>
public class SetupWizardGuardTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;
    private readonly ITestOutputHelper _out;

    public SetupWizardGuardTests(WebApplicationFactory<Program> factory, ITestOutputHelper output)
    {
        _factory = factory;
        _out = output;
    }

    [Fact]
    public void Every_wizard_action_checks_that_the_site_is_not_installed_before_anything_else()
    {
        var source = File.ReadAllText(Path.Combine(ListingHeadingSourceTests.RepoRoot(), "Blog.Web", "Controllers", "SetupController.cs"));
        var actions = Regex.Matches(source, @"public (?:async Task<IActionResult>|IActionResult) (\w+)\(([^)]*)\)\s*(=>|\{)");
        Assert.True(actions.Count >= 9, "SetupController has fewer actions than expected; the scan is not reading it correctly.");

        var unguarded = new List<string>();
        foreach (Match action in actions)
        {
            var name = action.Groups[1].Value;
            if (name == "Complete") continue;   // a static "you are done" page: it reads and writes nothing
            // The guard is the first statement of the body, before any input is looked at.
            var body = source[(action.Index + action.Length)..];
            var first = body.TrimStart().Split('\n')[0].Trim();
            if (action.Groups[3].Value != "{" || first != "var guard = await GuardAsync();") unguarded.Add(name);
        }
        Assert.True(unguarded.Count == 0, "Setup actions that do not start with the installed-site guard: " + string.Join(", ", unguarded));

        // And the account is not created without a last look, so two launches cannot both make an Admin.
        var launch = source[source.IndexOf("public async Task<IActionResult> Launch()", StringComparison.Ordinal)..];
        Assert.True(launch.IndexOf("AnyUsersExistAsync()", StringComparison.Ordinal) < launch.IndexOf("_users.CreateAsync(user)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task On_an_installed_site_posting_the_wizard_creates_no_account()
    {
        if (!TestDatabase.Available(_factory)) { _out.WriteLine("Database unavailable; skipping."); return; }
        var cs = _factory.Services.GetRequiredService<IConfiguration>().GetConnectionString("DefaultConnection")!;
        await using var conn = new SqlConnection(cs);
        if (await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM Users") == 0) { _out.WriteLine("No users: this database is not an installed site; skipping."); return; }

        var email = $"zz-setup-probe-{Guid.NewGuid():N}@example.invalid";
        var usersBefore = await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM Users");
        var adminsBefore = await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM Users WHERE Role = 'Admin'");

        try
        {
            // An anonymous visitor: one cookie jar, and the anti-forgery token any visitor is given.
            var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });
            var signIn = await (await client.GetAsync("/account/login")).Content.ReadAsStringAsync();
            var token = Regex.Match(signIn, "name=\"__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)\"").Groups[1].Value;
            Assert.False(string.IsNullOrEmpty(token), "The sign-in page should carry an anti-forgery token.");

            async Task<HttpResponseMessage> Post(string path, params (string Key, string Value)[] fields)
            {
                var form = fields.ToDictionary(f => f.Key, f => f.Value);
                form["__RequestVerificationToken"] = token;
                return await client.PostAsync(path, new FormUrlEncodedContent(form));
            }

            var step2 = await Post("/setup/savestep2", ("blogName", "Taken over"), ("tagline", "x"));
            var step3 = await Post("/setup/savestep3", ("email", email), ("password", "Correct-Horse-9"), ("confirmPassword", "Correct-Horse-9"));
            var launch = await Post("/setup/launch");

            var created = await conn.ExecuteScalarAsync<string?>("SELECT Role FROM Users WHERE Email = @email", new { email });
            _out.WriteLine($"launch answered {(int)launch.StatusCode} to {launch.Headers.Location}; account created: {created ?? "none"}");

            foreach (var (name, response) in new[] { ("savestep2", step2), ("savestep3", step3), ("launch", launch) })
            {
                Assert.True(response.StatusCode == HttpStatusCode.Redirect, $"/setup/{name} answered {(int)response.StatusCode}; an installed site sends it away.");
                var to = response.Headers.Location?.ToString() ?? "";
                Assert.DoesNotContain("/setup", to, StringComparison.OrdinalIgnoreCase);
            }

            Assert.Equal(0, await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM Users WHERE Email = @email", new { email }));
            Assert.Equal(usersBefore, await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM Users"));
            Assert.Equal(adminsBefore, await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM Users WHERE Role = 'Admin'"));
        }
        finally
        {
            // If the guard is ever lost this test fails above, and must not leave the account behind.
            await conn.ExecuteAsync(@"DELETE FROM Settings WHERE UserId IN (SELECT Id FROM Users WHERE Email = @email);
                                      DELETE FROM Users WHERE Email = @email;", new { email });
        }
    }
}

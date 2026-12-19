using System.Net;
using Blog.Web.Services;
using Dapper;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;

namespace Blog.Tests;

/// <summary>
/// A preview link opens the post. The token in it is mixed-case, and the redirect that sends
/// mixed-case page addresses to their lowercase form rewrote it, so every preview link answered 404:
/// the reviewer was redirected to a lowercased token that no longer verified. Nothing had ever issued
/// a real token and followed it (the only test used the text "not-a-real-token"), so this went unseen.
/// </summary>
public class PreviewLinkFlowTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;
    private readonly ITestOutputHelper _out;

    public PreviewLinkFlowTests(WebApplicationFactory<Program> factory, ITestOutputHelper output)
    {
        _factory = factory;
        _out = output;
    }

    [Fact]
    public async Task A_link_issued_for_a_post_opens_that_post_and_is_not_redirected()
    {
        if (!TestDatabase.Available(_factory)) { _out.WriteLine("Database unavailable; skipping."); return; }
        var cs = _factory.Services.GetRequiredService<IConfiguration>().GetConnectionString("DefaultConnection")!;
        await using var conn = new SqlConnection(cs);
        var post = await conn.QueryFirstOrDefaultAsync<(Guid Id, string Title)>(
            "SELECT TOP 1 Id, Title FROM Posts WHERE Status <> 'Trashed' AND LEN(Title) > 3 ORDER BY CreatedAt DESC");
        if (post.Id == Guid.Empty) { _out.WriteLine("No post in this database; skipping."); return; }

        var links = _factory.Services.GetRequiredService<PreviewLinkService>();
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        // Several tokens: a token is random, and one that happened to hold no capital letter would pass by luck.
        for (var i = 0; i < 5; i++)
        {
            var token = links.Issue(post.Id);
            Assert.True(token.Any(char.IsUpper), "A Data Protection token is expected to be mixed-case; if it never is, this test no longer checks the fault.");

            var response = await client.GetAsync("/preview/" + Uri.EscapeDataString(token));
            Assert.True(response.StatusCode == HttpStatusCode.OK,
                $"The preview link answered {(int)response.StatusCode} {response.Headers.Location}; it must open the post.");
            var html = await response.Content.ReadAsStringAsync();
            Assert.Contains(WebUtility.HtmlEncode(post.Title), html);
            Assert.Contains("noindex", html);   // a preview is never indexed
        }
    }

    [Fact]
    public async Task Mixed_case_page_addresses_are_still_sent_to_lowercase_and_a_damaged_token_is_a_404()
    {
        if (!TestDatabase.Available(_factory)) { _out.WriteLine("Database unavailable; skipping."); return; }
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var page = await client.GetAsync("/Some-Mixed-Case-Address");
        Assert.Equal(HttpStatusCode.MovedPermanently, page.StatusCode);
        Assert.Equal("/some-mixed-case-address", page.Headers.Location!.OriginalString);

        // A preview address is never rewritten, however it is typed; a token that does not verify is simply not found.
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/PREVIEW/Not-A-Real-Token")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/preview/Not-A-Real-Token")).StatusCode);
    }

    [Fact]
    public void No_other_route_carries_a_case_sensitive_token_in_its_path()
    {
        // The redirect lowercases every extension-less GET path. Anything that puts a Data Protection token,
        // or any other case-sensitive secret, in a path needs the same exemption as /preview/ or it breaks the
        // same way. Tokens in this app's other links are lowercase hex or travel in the query string.
        var root = ListingHeadingSourceTests.RepoRoot();
        var program = File.ReadAllText(Path.Combine(root, "Blog.Web", "Program.cs"));
        Assert.Contains("CaseSensitivePaths.Keeps(path)", program);

        var offenders = new List<string>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "Blog.Web", "Controllers"), "*.cs", SearchOption.AllDirectories))
        {
            var source = File.ReadAllText(file);
            foreach (System.Text.RegularExpressions.Match route in System.Text.RegularExpressions.Regex.Matches(source, "\\[HttpGet\\(\"([^\"]*\\{token[^\"]*)\"\\)\\]"))
            {
                var template = route.Groups[1].Value;
                var first = "/" + template.TrimStart('/').Split('/')[0] + "/x";
                var controllerRoute = System.Text.RegularExpressions.Regex.Match(source, "\\[Route\\(\"([^\"]+)\"\\)\\]").Groups[1].Value;
                var full = "/" + (controllerRoute.Length > 0 && !template.StartsWith('/') ? controllerRoute.Trim('/') + "/" : "") + template.TrimStart('/');
                if (!Blog.Core.Services.CaseSensitivePaths.Keeps(full.Replace("{token}", "AbC")) && !KnownLowercaseTokenRoutes.Contains(full))
                    offenders.Add(Path.GetFileName(file) + ": " + full);
            }
        }
        Assert.True(offenders.Count == 0, "Routes with a {token} in the path that the lowercase redirect would rewrite. Exempt them in CaseSensitivePaths, or list them here if the token is always lowercase: " + string.Join("; ", offenders));
    }

    // Tokens generated as lowercase hex (Guid "N" or hex of random bytes): lowercasing the path changes nothing.
    private static readonly HashSet<string> KnownLowercaseTokenRoutes = new(StringComparer.OrdinalIgnoreCase)
    {
        "/newsletter/confirm/{token}", "/newsletter/unsubscribe/{token}",
    };
}

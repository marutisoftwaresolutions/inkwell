using System.Net;
using Blog.Core.Domain;
using Blog.Core.Interfaces;
using Blog.Core.Services;
using Blog.Web.Controllers;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Blog.Tests;

/// <summary>
/// Crawlers are grouped by what their operators say they are for (vendor pages re-read 2026-12-13): search,
/// AI search and answers, pages a person asked for, training, advertising, and robots.txt control tokens.
/// The identifier, robots.txt and the AI Crawlers report must agree on it.
/// </summary>
public class CrawlerRoleTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;
    public CrawlerRoleTests(WebApplicationFactory<Program> factory) => _factory = factory;

    // Each token as its operator spells it, inside a user-agent shaped like the ones they publish. Anthropic and
    // Google give tokens without full strings, and Amazon's examples carry placeholders, so those are typical shapes.
    [Theory]
    [InlineData("Mozilla/5.0 AppleWebKit/537.36 (KHTML, like Gecko; compatible; Claude-User/1.0; +Claude-User@anthropic.com)", "Claude-User", "Anthropic", CrawlerRole.UserRequested)]
    [InlineData("Mozilla/5.0 AppleWebKit/537.36 (KHTML, like Gecko; compatible; Claude-SearchBot/1.0; +Claude-SearchBot@anthropic.com)", "Claude-SearchBot", "Anthropic", CrawlerRole.AiSearch)]
    [InlineData("Mozilla/5.0 AppleWebKit/537.36 (KHTML, like Gecko; compatible; Amzn-SearchBot/0.1) Chrome/119.0.6045.214 Safari/537.36", "Amzn-SearchBot", "Amazon", CrawlerRole.AiSearch)]
    [InlineData("Mozilla/5.0 AppleWebKit/537.36 (KHTML, like Gecko; compatible; Amzn-User/0.1) Chrome/119.0.6045.214 Safari/537.36", "Amzn-User", "Amazon", CrawlerRole.UserRequested)]
    [InlineData("Mozilla/5.0 AppleWebKit/537.36 (KHTML, like Gecko; compatible; Amazonbot/0.1; +https://developer.amazon.com/support/amazonbot) Chrome/119.0.6045.214 Safari/537.36", "Amazonbot", "Amazon", CrawlerRole.Training)]
    [InlineData("Mozilla/5.0 (compatible; Google-Agent)", "Google-Agent", "Google", CrawlerRole.UserRequested)]
    [InlineData("Mozilla/5.0 (compatible; Google-GeminiNotebook)", "Google-GeminiNotebook", "Google", CrawlerRole.UserRequested)]
    [InlineData("Mozilla/5.0 (compatible; Google-CloudVertexBot)", "Google-CloudVertexBot", "Google", CrawlerRole.AiSearch)]
    [InlineData("Mozilla/5.0 AppleWebKit/537.36 (KHTML, like Gecko); compatible; ChatGPT-User/1.0; +https://openai.com/bot", "ChatGPT-User", "OpenAI", CrawlerRole.UserRequested)]
    [InlineData("Mozilla/5.0 AppleWebKit/537.36 (KHTML, like Gecko); compatible; GPTBot/1.4; +https://openai.com/gptbot", "GPTBot", "OpenAI", CrawlerRole.Training)]
    [InlineData("Mozilla/5.0; compatible; OAI-SearchBot/1.4; +https://openai.com/searchbot", "OAI-SearchBot", "OpenAI", CrawlerRole.AiSearch)]
    [InlineData("DuckAssistBot/1.2; (+http://duckduckgo.com/duckassistbot.html)", "DuckAssistBot", "DuckDuckGo", CrawlerRole.AiSearch)]
    [InlineData("meta-externalads/1.1", "Meta-ExternalAds", "Meta", CrawlerRole.Advertising)]
    [InlineData("Mozilla/5.0 (compatible; Googlebot/2.1; +http://www.google.com/bot.html)", "Googlebot", "Google", CrawlerRole.Search)]
    public void Each_crawler_is_named_with_its_role(string ua, string name, string op, CrawlerRole role)
    {
        var id = CrawlerIdentifier.Identify(ua);
        Assert.NotNull(id);
        Assert.Equal(name, id!.Name);
        Assert.Equal(op, id.Operator);
        Assert.Equal(role, id.Role);
        Assert.Equal(role != CrawlerRole.Search, id.IsAi);
    }

    [Fact]
    public void A_new_name_is_not_mistaken_for_its_neighbour()
    {
        // Amzn-SearchBot and Amzn-User share a prefix; Claude-SearchBot and Claude-User both start "claude-".
        Assert.Equal("Amzn-SearchBot", CrawlerIdentifier.Identify("compatible; Amzn-SearchBot/0.1")!.Name);
        Assert.Equal("Claude-SearchBot", CrawlerIdentifier.Identify("compatible; Claude-SearchBot/1.0")!.Name);
        Assert.Equal("ClaudeBot", CrawlerIdentifier.Identify("compatible; ClaudeBot/1.0")!.Name);
        Assert.Null(CrawlerIdentifier.Identify("Mozilla/5.0 (Windows NT 10.0) Chrome/131.0 Safari/537.36 Google"));
    }

    [Fact]
    public void Only_the_fetchers_whose_operators_say_so_are_marked_as_possibly_ignoring_robots_txt()
    {
        var ignoring = CrawlerIdentifier.Known.Where(c => c.MayIgnoreRobots).Select(c => c.Name).OrderBy(n => n).ToList();
        Assert.Equal(new[] { "Amzn-User", "ChatGPT-User", "Google-Agent", "Google-GeminiNotebook", "Meta-ExternalFetcher", "Perplexity-User" }
            .OrderBy(n => n), ignoring);
        // A person's request is the only reason an operator gives; an automatic crawler is never marked.
        Assert.All(CrawlerIdentifier.Known.Where(c => c.MayIgnoreRobots), c => Assert.Equal(CrawlerRole.UserRequested, c.Role));
    }

    [Fact]
    public void Control_tokens_are_the_two_that_never_send_a_request()
    {
        var control = CrawlerIdentifier.Known.Where(c => c.Role == CrawlerRole.ControlToken).Select(c => c.Name).ToList();
        Assert.Equal(new[] { "Google-Extended", "Applebot-Extended" }, control);
    }

    [Fact]
    public void Robots_txt_groups_agree_with_the_identifiers_roles()
    {
        var expected = new Dictionary<string, CrawlerRole[]>
        {
            ["Search engines"] = [CrawlerRole.Search],
            ["AI search and answers"] = [CrawlerRole.AiSearch],
            ["Pages a person asked"] = [CrawlerRole.UserRequested],
            ["AI training"] = [CrawlerRole.Training, CrawlerRole.ControlToken],
            ["Advertising"] = [CrawlerRole.Advertising],
        };
        foreach (var (role, tokens) in SeoDocuments.AllowedCrawlerGroups)
        {
            var allowedRoles = expected.Single(e => role.StartsWith(e.Key, StringComparison.Ordinal)).Value;
            foreach (var token in tokens)
            {
                var id = CrawlerIdentifier.Known.FirstOrDefault(k => k.Name == token);
                if (id is null) continue;   // FacebookBot: a legacy robots name with no user-agent to recognise
                Assert.True(allowedRoles.Contains(id.Role), $"{token} is listed under \"{role}\" but its role is {id.Role}");
            }
        }
    }

    [Fact]
    public void Every_ai_crawler_with_a_robots_token_is_either_allowed_or_refused_by_name()
    {
        // Google's user-triggered fetchers publish no robots.txt token, so naming them would mean nothing.
        var noToken = new[] { "Google-Agent", "Google-GeminiNotebook" };
        var named = SeoDocuments.AllowedCrawlers.Concat(SeoDocuments.BlockedCrawlers).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var missing = CrawlerIdentifier.Known
            .Where(c => c.IsAi && !noToken.Contains(c.Name) && !named.Contains(c.Name))
            .Select(c => c.Name).ToList();
        Assert.True(missing.Count == 0, "Not in robots.txt: " + string.Join(", ", missing));
    }

    [Fact]
    public void Robots_txt_says_what_each_named_crawler_is_for_above_the_shared_group()
    {
        var robots = SeoDocuments.RobotsTxt("https://example.com");
        var header = robots[..robots.IndexOf("User-agent: *", StringComparison.Ordinal)];
        Assert.Contains("#   AI search and answers, which link their sources: OAI-SearchBot, Claude-SearchBot", header);
        Assert.Contains("may not follow robots.txt): ChatGPT-User, Claude-User, Perplexity-User", header);
        Assert.Contains("#   AI training, allowed: GPTBot, ClaudeBot, Google-Extended", header);
        Assert.Contains("User-agent: Amzn-SearchBot", robots);
        Assert.Contains("User-agent: Claude-SearchBot", robots);
        // Every line of the header is a comment, so no parser can read it as a group.
        Assert.All(header.Split('\n', StringSplitOptions.RemoveEmptyEntries), l => Assert.StartsWith("#", l));
    }

    [Fact]
    public void The_report_groups_ai_crawlers_by_role_and_hides_control_tokens_nobody_claimed()
    {
        static CrawlerActivity A(string name, int visits = 0)
        {
            var k = CrawlerIdentifier.Known.Single(c => c.Name == name);
            return new CrawlerActivity { Crawler = name, IsAi = k.IsAi, Role = k.Role, MayIgnoreRobots = k.MayIgnoreRobots, Visits = visits };
        }

        var groups = AiCrawlersController.GroupByRole([
            A("GPTBot", 3), A("ChatGPT-User"), A("OAI-SearchBot", 1), A("Google-Extended"), A("Applebot-Extended", 2),
            A("OAI-AdsBot"), A("Googlebot", 9)]);

        Assert.Equal(new[] { CrawlerRole.AiSearch, CrawlerRole.UserRequested, CrawlerRole.Training, CrawlerRole.Advertising },
            groups.Select(g => g.Role));
        var training = groups.Single(g => g.Role == CrawlerRole.Training).Crawlers.Select(c => c.Crawler).ToList();
        Assert.Contains("GPTBot", training);
        Assert.Contains("Applebot-Extended", training);       // something claimed the name: shown
        Assert.DoesNotContain("Google-Extended", training);   // a switch with no visits: named in a note, not a zero row
        Assert.DoesNotContain(groups.SelectMany(g => g.Crawlers), c => c.Crawler == "Googlebot");
    }

    [Fact]
    public async Task The_report_page_shows_the_role_tables_and_the_robots_txt_warning()
    {
        if (!TestDatabase.Available(_factory)) return;   // no database on this machine: skip
        using var factory = _factory.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
        {
            s.AddAuthentication(AdminPagesSmokeTests.TestAdminAuthHandler.SchemeName)
             .AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, AdminPagesSmokeTests.TestAdminAuthHandler>(AdminPagesSmokeTests.TestAdminAuthHandler.SchemeName, _ => { });
            s.PostConfigure<Microsoft.AspNetCore.Authentication.AuthenticationOptions>(o =>
            {
                o.DefaultAuthenticateScheme = AdminPagesSmokeTests.TestAdminAuthHandler.SchemeName;
                o.DefaultChallengeScheme = AdminPagesSmokeTests.TestAdminAuthHandler.SchemeName;
            });
        }));
        using (var scope = factory.Services.CreateScope())
        {
            var admin = await scope.ServiceProvider.GetRequiredService<IUserRepository>().GetFirstAdminAsync();
            if (admin is null) return;
            if (AdminPagesSmokeTests.TestAdminAuthHandler.UserId == Guid.Empty) AdminPagesSmokeTests.TestAdminAuthHandler.UserId = admin.Id;
        }

        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var res = await client.GetAsync("/admin/ai-crawlers?days=7");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var html = await res.Content.ReadAsStringAsync();

        Assert.Contains("id=\"crawlers-aisearch\"", html);
        Assert.Contains("id=\"crawlers-userrequested\"", html);
        Assert.Contains("id=\"crawlers-training\"", html);
        Assert.Contains("data-robots-warning", html);
        Assert.Contains("Amazon, Google, Meta, OpenAI and Perplexity say their fetchers", OrderedWarning(html));
        Assert.Contains("Claude-SearchBot", html);
    }

    // The warning names operators in the table's order (most visits first); sort them so the assertion is stable.
    private static string OrderedWarning(string html)
    {
        var start = html.IndexOf("data-robots-warning", StringComparison.Ordinal);
        var text = html[(html.IndexOf('>', start) + 1)..html.IndexOf(" say their fetchers", start, StringComparison.Ordinal)].Trim();
        var names = text.Replace(" and ", ", ").Split(", ", StringSplitOptions.TrimEntries).OrderBy(n => n, StringComparer.Ordinal).ToList();
        return string.Join(", ", names.Take(names.Count - 1)) + " and " + names[^1] + " say their fetchers";
    }
}

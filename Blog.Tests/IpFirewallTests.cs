using Blog.Web.Services.Security;
using Xunit;

namespace Blog.Tests;

/// <summary>
/// Guards the two pure pieces of the IP firewall: what counts as an attack, and who can never be
/// blocked. Both decide whether real visitors — or Googlebot — get locked out, so the safety
/// cases matter as much as the detection cases.
/// </summary>
public class ThreatScorerTests
{
    [Theory]
    [InlineData("/wp-login.php")]
    [InlineData("/7.php")]
    [InlineData("/xmlrpc.php")]
    [InlineData("/wp-admin/setup-config.php")]
    [InlineData("/phpmyadmin/index.php")]
    [InlineData("/.env")]
    [InlineData("/.git/config")]
    [InlineData("/vendor/phpunit/phpunit/src/Util/PHP/eval-stdin.php")]
    [InlineData("/cgi-bin/test.cgi")]
    [InlineData("/../../etc/passwd")]
    [InlineData("/actuator/env")]
    [InlineData("/autodiscover/autodiscover.xml")]
    [InlineData("/backup.sql")]
    [InlineData("/wp/")]          // seen in production: bare WordPress root scan
    [InlineData("/wordpress/")]
    public void Probe_paths_score_as_exploit_attempts(string path)
    {
        var verdict = ThreatScorer.Score(path, null, 404, isProtectedCrawler: false);
        Assert.Equal(ThreatScorer.ProbeScore, verdict.Score);
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/best-optical-shop-pos-software-2026")]
    [InlineData("/category/optical-software")]
    [InlineData("/author/hitarth")]
    [InlineData("/uploads/2026/07/cover.webp")]
    [InlineData("/.well-known/security.txt")]
    [InlineData("/feed")]
    [InlineData("/sitemap.xml")]
    public void Ordinary_pages_never_score_when_they_succeed(string path)
    {
        var verdict = ThreatScorer.Score(path, null, 200, isProtectedCrawler: false);
        Assert.False(verdict.IsThreat);
    }

    [Fact]
    public void A_missing_page_is_only_worth_one_point()
    {
        var verdict = ThreatScorer.Score("/old-post-that-moved", null, 404, isProtectedCrawler: false);
        Assert.Equal(ThreatScorer.MissScore, verdict.Score);
    }

    [Fact]
    public void Two_probes_are_enough_to_cross_the_default_threshold()
    {
        // Default threshold is 10: two exploit probes (5 each) block, ten stray 404s block.
        Assert.True(ThreatScorer.ProbeScore * 2 >= 10);
        Assert.True(ThreatScorer.MissScore * 9 < 10);
    }

    [Fact]
    public void A_head_request_is_never_scored_because_this_site_405s_every_head()
    {
        // Production answers HEAD / and HEAD /robots.txt with 405, so scoring 405 would block
        // uptime monitors and link checkers rather than attackers.
        Assert.False(ThreatScorer.Score("/", null, 405, isProtectedCrawler: false).IsThreat);
        Assert.False(ThreatScorer.Score("/robots.txt", null, 405, isProtectedCrawler: false).IsThreat);

        // A HEAD-based scanner still trips on the path itself.
        Assert.Equal(ThreatScorer.ProbeScore,
            ThreatScorer.Score("/wp/", null, 405, isProtectedCrawler: false).Score);
    }

    [Fact]
    public void Injection_payloads_in_the_query_string_score()
    {
        var verdict = ThreatScorer.Score("/", "?id=1 UNION SELECT password FROM users", 200, isProtectedCrawler: false);
        Assert.Equal(ThreatScorer.ProbeScore, verdict.Score);
    }

    [Fact]
    public void Site_search_may_contain_anything_a_visitor_types()
    {
        // A reader searching for these words must not be treated as an attacker.
        var verdict = ThreatScorer.Score("/search", "?q=how to union select lens data", 200, isProtectedCrawler: false);
        Assert.False(verdict.IsThreat);
    }

    [Fact]
    public void Protected_crawlers_are_never_penalised_for_dead_links()
    {
        var verdict = ThreatScorer.Score("/a-post-we-deleted", null, 404, isProtectedCrawler: true);
        Assert.False(verdict.IsThreat);
    }

    [Fact]
    public void A_spoofed_crawler_user_agent_does_not_excuse_an_exploit_probe()
    {
        // Real search engines never request wp-login.php, so claiming to be one earns no pass here.
        var verdict = ThreatScorer.Score("/wp-login.php", null, 404, isProtectedCrawler: true);
        Assert.Equal(ThreatScorer.ProbeScore, verdict.Score);
    }

    [Theory]
    [InlineData("Mozilla/5.0 (compatible; Googlebot/2.1; +http://www.google.com/bot.html)")]
    [InlineData("Mozilla/5.0 (compatible; bingbot/2.0; +http://www.bing.com/bingbot.htm)")]
    [InlineData("Mozilla/5.0 (compatible; ClaudeBot/1.0; +claudebot@anthropic.com)")]
    [InlineData("Mozilla/5.0 AppleWebKit/537.36 (compatible; GPTBot/1.1; +https://openai.com/gptbot)")]
    public void Search_and_AI_crawlers_are_recognised(string userAgent) =>
        Assert.True(ThreatScorer.IsProtectedCrawler(userAgent));

    [Theory]
    [InlineData("Mozilla/5.0 (Windows NT 10.0; Win64; x64) Chrome/126.0 Safari/537.36")]
    [InlineData("python-requests/2.31.0")]
    [InlineData("")]
    public void Everything_else_is_treated_as_an_ordinary_client(string userAgent) =>
        Assert.False(ThreatScorer.IsProtectedCrawler(userAgent));

    // ── The protected list follows the crawlers Inkwell names and permits (invariant 3) ──

    /// <summary>Every crawler the visit report names or robots.txt permits, bar the scrapers robots.txt refuses.</summary>
    public static IEnumerable<object[]> NamedAndPermittedCrawlers() =>
        Blog.Core.Services.CrawlerIdentifier.Known.Select(c => c.Name)
            .Concat(Blog.Core.Services.SeoDocuments.AllowedCrawlers)
            .Where(n => !Blog.Core.Services.SeoDocuments.BlockedCrawlers.Contains(n, StringComparer.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(n => new object[] { n });

    [Theory]
    [MemberData(nameof(NamedAndPermittedCrawlers))]
    public void A_crawler_Inkwell_names_or_permits_is_never_blocked_for_dead_links_but_still_scores_for_probes(string name)
    {
        var userAgent = $"Mozilla/5.0 (compatible; {name}/1.0; +https://example.invalid/bot)";
        Assert.True(ThreatScorer.IsProtectedCrawler(userAgent), name + " is named or permitted but not protected.");

        // Ambiguous signals never count against it...
        Assert.False(ThreatScorer.Score("/a-post-we-deleted", null, 404, isProtectedCrawler: true).IsThreat);
        Assert.False(ThreatScorer.Score("/admin/posts", null, 403, isProtectedCrawler: true).IsThreat);
        // ...but a real crawler never asks for these, so the name buys nothing here.
        Assert.Equal(ThreatScorer.ProbeScore, ThreatScorer.Score("/wp-login.php", null, 404, isProtectedCrawler: true).Score);
        Assert.Equal(ThreatScorer.ProbeScore, ThreatScorer.Score("/.env", null, 404, isProtectedCrawler: true).Score);
        Assert.True(ThreatScorer.Score("/", "?id=1 UNION SELECT password FROM users", 200, isProtectedCrawler: true).IsThreat);
    }

    [Theory]
    [InlineData("Perplexity-User")]
    [InlineData("Meta-ExternalAgent")]
    [InlineData("Claude-User")]
    [InlineData("OAI-AdsBot")]
    [InlineData("Meta-ExternalFetcher")]
    [InlineData("MistralAI-User")]
    public void The_crawlers_that_were_missing_until_november_2026_are_protected(string name) =>
        Assert.Contains(name.ToLowerInvariant(), ThreatScorer.ProtectedCrawlerTokens);

    [Theory]
    [InlineData("Mozilla/5.0 (compatible; Bytespider; https://zhanzhang.toutiao.com/)")]
    [InlineData("omgili/0.5 +http://omgili.com")]
    [InlineData("Mozilla/5.0 AppleWebKit/537.36 (KHTML, like Gecko; compatible; MistralAI-Training/1.0; +https://docs.mistral.ai/robots)")]
    [InlineData("meta-externalads/1.1 (+https://developers.facebook.com/docs/sharing/webmasters/web-crawlers)")]
    public void A_scraper_robots_txt_refuses_gets_no_protection(string userAgent) =>
        Assert.False(ThreatScorer.IsProtectedCrawler(userAgent));

    [Fact]
    public void CCBot_keeps_its_protection_although_robots_txt_refuses_it()
    {
        // Owner decision 2026-11-29: it was protected before the list was tied to robots.txt and stays so.
        Assert.Contains("CCBot", Blog.Core.Services.SeoDocuments.BlockedCrawlers);
        Assert.True(ThreatScorer.IsProtectedCrawler("Mozilla/5.0 (compatible; CCBot/2.0; +https://commoncrawl.org/faq/)"));
        Assert.Equal(ThreatScorer.ProbeScore, ThreatScorer.Score("/wp-login.php", null, 404, isProtectedCrawler: true).Score);
    }

    [Fact]
    public void No_protected_token_is_short_or_generic_enough_to_match_a_browser()
    {
        foreach (var token in ThreatScorer.ProtectedCrawlerTokens)
            Assert.True(token.Length >= 5, $"\"{token}\" is too short to be a safe substring match.");
        foreach (var browser in new[]
        {
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36",
            "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.1 Safari/605.1.15",
            "Mozilla/5.0 (iPhone; CPU iPhone OS 18_1 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.1 Mobile/15E148 Safari/604.1",
            "Mozilla/5.0 (X11; Linux x86_64; rv:133.0) Gecko/20100101 Firefox/133.0",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36 Edg/131.0.0.0",
            "curl/8.11.0", "Go-http-client/2.0", "python-requests/2.32.3",
        })
            Assert.False(ThreatScorer.IsProtectedCrawler(browser), browser);
    }
    [Fact]
    public void An_api_401_is_not_scored_but_an_api_probe_and_a_desk_401_are()
    {
        // An expired API token answers 401 on every call; a retrying integration must not block itself (ADR-0033).
        Assert.False(ThreatScorer.Score("/api/v1/posts/123", null, 401, isProtectedCrawler: false).IsThreat);
        Assert.False(ThreatScorer.Score("/api/v1/auth/login", null, 401, isProtectedCrawler: false).IsThreat);
        Assert.True(ThreatScorer.Score("/api/v1/posts", null, 403, isProtectedCrawler: false).IsThreat);
        Assert.True(ThreatScorer.Score("/admin/settings", null, 401, isProtectedCrawler: false).IsThreat);
        Assert.Equal(ThreatScorer.ProbeScore, ThreatScorer.Score("/api/v1/../../wp-login.php", null, 401, isProtectedCrawler: false).Score);
    }
}

public class IpAllowlistTests
{
    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    [InlineData("192.168.1.50")]
    [InlineData("10.20.30.40")]
    [InlineData("172.16.9.9")]
    public void Loopback_and_private_ranges_are_always_allowed(string ip) =>
        Assert.True(IpAllowlist.Parse(null).Contains(ip));

    [Fact]
    public void Public_addresses_are_not_allowed_by_default() =>
        Assert.False(IpAllowlist.Parse(null).Contains("203.0.113.7"));

    [Fact]
    public void Single_addresses_and_cidr_ranges_both_match()
    {
        var list = IpAllowlist.Parse("203.0.113.7\n198.51.100.0/24");

        Assert.True(list.Contains("203.0.113.7"));
        Assert.True(list.Contains("198.51.100.42"));
        Assert.False(list.Contains("203.0.113.8"));
        Assert.False(list.Contains("198.51.101.42"));
    }

    [Fact]
    public void Entries_may_be_separated_by_commas_or_newlines()
    {
        var list = IpAllowlist.Parse("203.0.113.7, 203.0.113.8;203.0.113.9");

        Assert.True(list.Contains("203.0.113.8"));
        Assert.True(list.Contains("203.0.113.9"));
    }

    [Fact]
    public void An_ipv4_client_on_a_dual_stack_socket_still_matches_its_ipv4_entry()
    {
        var list = IpAllowlist.Parse("203.0.113.7");
        Assert.True(list.Contains(System.Net.IPAddress.Parse("::ffff:203.0.113.7")));
    }

    [Fact]
    public void Unparseable_entries_are_reported_rather_than_silently_dropped()
    {
        var list = IpAllowlist.Parse("203.0.113.7, not-an-ip, 10.0.0.0/8");

        Assert.True(list.Contains("203.0.113.7"));
        Assert.Equal(["not-an-ip"], list.InvalidEntries);
    }
}

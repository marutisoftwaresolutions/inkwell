namespace Blog.Core.Services;

/// <summary>
/// Pure builders for the site's plain-text SEO/AEO documents. Kept free of web/DB types so the
/// exact crawler-permission strings can be unit-tested (this is where the Google-Extended token
/// bug lived — a test now guards it).
/// </summary>
public static class SeoDocuments
{
    /// <summary>
    /// Search engines and AI crawlers allowed to read every public page (ADR-0038). They share ONE group with
    /// <c>*</c>: a crawler obeys only the most specific group that names it, so when each had its own
    /// <c>Allow: /</c> group it ignored every Disallow below, and walked the filter URLs millions of times.
    /// Tokens re-read on every operator's own page on 2026-12-13 (see <see cref="CrawlerIdentifier"/>) and
    /// listed by what each is for, so the file reads as the decision it is. <c>anthropic-ai</c>,
    /// <c>Claude-Web</c> and <c>FacebookBot</c> are no longer on their operators' lists and are kept as
    /// harmless legacy names. Google's user-triggered fetchers have no robots.txt token and are not listed.
    /// </summary>
    public static readonly IReadOnlyList<(string Role, IReadOnlyList<string> Tokens)> AllowedCrawlerGroups =
    [
        ("Search engines", ["Googlebot", "Bingbot", "DuckDuckBot", "Applebot"]),
        ("AI search and answers, which link their sources",
            ["OAI-SearchBot", "Claude-SearchBot", "PerplexityBot", "DuckAssistBot", "Meta-WebIndexer",
             "MistralAI-Index", "Amzn-SearchBot", "Google-CloudVertexBot"]),
        ("Pages a person asked an assistant to read (several operators say these may not follow robots.txt)",
            ["ChatGPT-User", "Claude-User", "Perplexity-User", "Meta-ExternalFetcher", "MistralAI-User",
             "Amzn-User", "Claude-Web"]),
        ("AI training, allowed",
            ["GPTBot", "ClaudeBot", "Google-Extended", "Applebot-Extended", "Meta-ExternalAgent", "Amazonbot",
             "cohere-ai", "anthropic-ai", "FacebookBot"]),
        ("Advertising checks", ["OAI-AdsBot"]),
    ];

    /// <summary>Every token in <see cref="AllowedCrawlerGroups"/>, in order.</summary>
    public static readonly IReadOnlyList<string> AllowedCrawlers =
        AllowedCrawlerGroups.SelectMany(g => g.Tokens).ToList();

    /// <summary>
    /// Refused everything: scrapers with no citation value, and (owner decision 2026-11-29) the training and
    /// advertising crawlers added that day, MistralAI-Training and Meta-ExternalAds. Their visits are still
    /// counted in the crawler report; a crawler on this list earns no protection from the IP firewall.
    /// </summary>
    public static readonly IReadOnlyList<string> BlockedCrawlers = ["CCBot", "Bytespider", "omgili", "MistralAI-Training", "Meta-ExternalAds"];

    /// <summary>
    /// What no crawler needs: private areas, search results, previews, and listing filter/search parameters.
    /// Each parameter is matched after <c>?</c> or <c>&amp;</c> so a longer name that merely ends the same way
    /// is not caught. Pagination (<c>?page=</c>) stays crawlable, and no post, page or archive URL has a query.
    /// </summary>
    public static readonly IReadOnlyList<string> DisallowedPaths =
    [
        "/admin/", "/account/", "/setup/", "/api/", "/search", "/preview/",
        "/*?category=", "/*&category=",
        "/*?tags=", "/*&tags=",
        "/*?search=", "/*&search=",
        "/*?q=", "/*&q=",
    ];

    /// <summary>Builds the dynamic robots.txt body for the given absolute base URL.</summary>
    public static string RobotsTxt(string baseUrl)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("# Search engines and AI assistants: every public page, nothing private, no filter or search URLs.");
        sb.AppendLine("# One shared group on purpose: a crawler obeys only the group that names it, so these rules");
        sb.AppendLine("# must sit in the group every allowed crawler matches. Google-Extended is the exact token for");
        sb.AppendLine("# Google's AI training and grounding control.");
        sb.AppendLine("#");
        sb.AppendLine("# Named below, by what each is for:");
        foreach (var (role, tokens) in AllowedCrawlerGroups)
            sb.AppendLine($"#   {role}: {string.Join(", ", tokens)}");
        sb.AppendLine("User-agent: *");
        foreach (var bot in AllowedCrawlers) sb.AppendLine($"User-agent: {bot}");
        sb.AppendLine("Allow: /");
        foreach (var path in DisallowedPaths) sb.AppendLine($"Disallow: {path}");
        sb.AppendLine();
        sb.AppendLine("# Scrapers, and training and advertising crawlers with no citation value: refused");
        foreach (var bot in BlockedCrawlers)
        {
            sb.AppendLine($"User-agent: {bot}");
            sb.AppendLine("Disallow: /");
            sb.AppendLine();
        }
        sb.AppendLine($"Sitemap: {baseUrl}/sitemap.xml");
        return sb.ToString();
    }
}

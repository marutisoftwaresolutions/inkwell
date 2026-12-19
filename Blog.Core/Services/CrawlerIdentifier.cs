namespace Blog.Core.Services;

/// <summary>
/// What a crawler is for, as its operator describes it. The report groups by this, robots.txt is ordered by it,
/// and it is the distinction an operator actually decides on: being found, being quoted when someone asks,
/// and being used as training data are three different trades.
/// </summary>
public enum CrawlerRole
{
    /// <summary>Classic search indexing (Googlebot, Bingbot).</summary>
    Search,
    /// <summary>Indexing for an AI search or answer product that links its sources; the operator says it is not training.</summary>
    AiSearch,
    /// <summary>Fetching one page because a person asked an assistant about it; not an automatic crawl.</summary>
    UserRequested,
    /// <summary>Collecting content that may be used to train AI models.</summary>
    Training,
    /// <summary>Checking pages for an advertising product.</summary>
    Advertising,
    /// <summary>A robots.txt token that controls how content is used; the operator says it never sends requests of its own.</summary>
    ControlToken,
}

/// <summary>A crawler we can name, and who operates it.</summary>
/// <param name="Name">Canonical bot name as its operator publishes it, e.g. "GPTBot".</param>
/// <param name="Operator">Who runs it, e.g. "OpenAI" — the useful grouping for a report.</param>
/// <param name="IsAi">True for AI answer engines and training crawlers; false for classic search.</param>
/// <param name="Purpose">What the operator says it is for, so an operator can decide about robots.txt.</param>
public record CrawlerIdentity(string Name, string Operator, bool IsAi, string Purpose)
{
    /// <summary>What the operator says the crawler is for.</summary>
    public CrawlerRole Role { get; init; } = IsAi ? CrawlerRole.Training : CrawlerRole.Search;

    /// <summary>True when the operator's own page says this agent may not follow robots.txt.</summary>
    public bool MayIgnoreRobots { get; init; }
}

/// <summary>
/// Names the crawler behind a request from its user-agent.
///
/// Deliberately conservative: it only reports crawlers whose tokens are published by their operator,
/// and returns null for anything else rather than guessing. A user-agent is self-asserted and can be
/// forged, so this identifies *claimed* identity — fine for a visibility report, and never used for
/// an access decision (the firewall makes those on behaviour, not on a name).
///
/// Tokens change. Re-verify against each operator's published documentation rather than trusting
/// this list indefinitely — the SEO/AEO Rule requires it, and `Googlebot-Extended` was already wrong
/// here once before being corrected to `Google-Extended`. Every vendor page was re-read on 2026-12-13:
/// OpenAI (developers.openai.com/api/docs/bots), Anthropic (support.claude.com article 8896518),
/// Perplexity (docs.perplexity.ai/guides/bots), Google (common crawlers, special-case crawlers and
/// user-triggered fetchers), Apple (support.apple.com/en-us/119829), Meta (developers.facebook.com
/// web-crawlers), Mistral (docs.mistral.ai/robots), Amazon (developer.amazon.com/amazonbot), DuckDuckGo
/// (DuckAssistBot and DuckDuckBot pages) and Common Crawl (commoncrawl.org/ccbot). That pass added
/// Claude-User, Claude-SearchBot, Amzn-SearchBot, Amzn-User, Google-Agent, Google-GeminiNotebook and
/// Google-CloudVertexBot, and marked Google-Extended and Applebot-Extended as control tokens: both
/// operators say those names never appear on a request. Cohere and ByteDance publish no crawler page
/// (Cohere's former URL returns 404), and anthropic-ai and Claude-Web are no longer on Anthropic's list;
/// those four are kept so old and imitation traffic is still named.
/// </summary>
public static class CrawlerIdentifier
{
    // Longest, most specific tokens first: "ChatGPT-User" must win over a bare "chatgpt", and
    // "Applebot-Extended" over "Applebot".
    private static readonly (string Token, CrawlerIdentity Identity)[] _known =
    [
        // ── AI search and answer products (they link their sources; operators say no training) ──
        ("oai-searchbot",        Answers("OAI-SearchBot",     "OpenAI",     "Surfacing pages in ChatGPT search results")),
        ("claude-searchbot",     Answers("Claude-SearchBot",  "Anthropic",  "Indexing to improve the quality of Claude's search results")),
        ("perplexitybot",        Answers("PerplexityBot",     "Perplexity", "Surfacing and linking pages in Perplexity's search results; not used to train AI models")),
        ("duckassistbot",        Answers("DuckAssistBot",     "DuckDuckGo", "Real-time crawling for DuckAssist answers, which cite their sources; not used to train AI models")),
        ("meta-webindexer",      Answers("Meta-WebIndexer",   "Meta",       "Indexing pages to improve Meta AI search results and citations")),
        ("mistralai-index",      Answers("MistralAI-Index",   "Mistral",    "Indexing the web for Mistral's search; not used for AI training")),
        ("amzn-searchbot",       Answers("Amzn-SearchBot",    "Amazon",     "Search experiences in Amazon products such as Alexa; not used to train AI models")),
        ("google-cloudvertexbot",Answers("Google-CloudVertexBot","Google",  "Crawling a site its owner connected to a Vertex AI agent")),

        // ── Fetched because a person asked an assistant (not automatic crawls) ──
        ("chatgpt-user",         Asked("ChatGPT-User",        "OpenAI",     "Fetching a page because a user asked ChatGPT about it; OpenAI says robots.txt rules may not apply", mayIgnoreRobots: true)),
        ("claude-user",          Asked("Claude-User",         "Anthropic",  "Fetching a page because a user asked Claude about it")),
        ("perplexity-user",      Asked("Perplexity-User",     "Perplexity", "Fetching a page because a user asked Perplexity; Perplexity says it generally ignores robots.txt", mayIgnoreRobots: true)),
        ("meta-externalfetcher", Asked("Meta-ExternalFetcher","Meta",       "Fetching a link because a user asked Meta AI; Meta says it may bypass robots.txt", mayIgnoreRobots: true)),
        ("mistralai-user",       Asked("MistralAI-User",      "Mistral",    "Fetching a page because a user asked Mistral's assistant")),
        ("amzn-user",            Asked("Amzn-User",           "Amazon",     "Fetching a page for a user action such as an Alexa question; Amazon says it may not follow all robots.txt rules", mayIgnoreRobots: true)),
        ("google-agent",         Asked("Google-Agent",        "Google",     "An agent on Google's servers acting on a user's request; Google says these fetchers generally ignore robots.txt", mayIgnoreRobots: true)),
        ("google-gemininotebook",Asked("Google-GeminiNotebook", "Google", "Reading a source a user added to a Gemini notebook; Google says these fetchers generally ignore robots.txt", mayIgnoreRobots: true)),
        ("claude-web",           Asked("Claude-Web",          "Anthropic",  "Legacy name, no longer on Anthropic's list; still seen in old and imitation traffic")),

        // ── Training (content may be used to train AI models) ──
        ("gptbot",               Training("GPTBot",           "OpenAI",     "Crawling content that may be used to train OpenAI's models")),
        ("claudebot",            Training("ClaudeBot",        "Anthropic",  "Collecting content that may contribute to training Claude")),
        ("anthropic-ai",         Training("anthropic-ai",     "Anthropic",  "Legacy name, no longer on Anthropic's list; still seen in old and imitation traffic")),
        ("meta-externalagent",   Training("Meta-ExternalAgent","Meta",      "Training Meta's AI models and indexing products")),
        ("mistralai-training",   Training("MistralAI-Training","Mistral",   "Building datasets to train Mistral's models")),
        ("amazonbot",            Training("Amazonbot",        "Amazon",     "Improving Amazon's products and services; Amazon says it may be used to train its AI models")),
        ("bytespider",           Training("Bytespider",       "ByteDance",  "Training data collection (no crawler page published by the operator)")),
        ("ccbot",                Training("CCBot",            "Common Crawl","Open web archive that many AI models are trained on")),
        ("cohere-ai",            Training("cohere-ai",        "Cohere",     "Training data collection (no crawler page published by the operator)")),

        // ── Robots.txt control tokens: they never send a request of their own ──
        ("google-extended",      Control("Google-Extended",   "Google",     "Controls whether content Google has already crawled may train Gemini and ground its answers; never fetches pages itself")),
        ("applebot-extended",    Control("Applebot-Extended", "Apple",      "Controls whether content Applebot has crawled may train Apple's foundation models; never fetches pages itself")),

        // ── Advertising ──
        ("oai-adsbot",           Ads("OAI-AdsBot",            "OpenAI",     "Checking a page that was submitted as an ad on ChatGPT; not used for training")),
        ("meta-externalads",     Ads("Meta-ExternalAds",      "Meta",       "Crawling to improve Meta's advertising and business products")),

        // ── Classic search, kept for contrast ────────────────────────────────
        ("googlebot",            Search("Googlebot",          "Google",     "Google Search indexing")),
        ("bingbot",              Search("Bingbot",            "Microsoft",  "Bing Search indexing, which also grounds Copilot answers")),
        ("duckduckbot",          Search("DuckDuckBot",        "DuckDuckGo", "DuckDuckGo indexing")),
        ("yandexbot",            Search("YandexBot",          "Yandex",     "Yandex indexing")),
        ("baiduspider",          Search("Baiduspider",        "Baidu",      "Baidu indexing")),
        ("applebot",             Search("Applebot",           "Apple",      "Spotlight, Siri and Safari search; Apple may also train models on it unless Applebot-Extended is refused")),
        ("slurp",                Search("Slurp",              "Yahoo",      "Yahoo indexing"))
    ];

    private static CrawlerIdentity Search(string name, string op, string purpose) =>
        new(name, op, false, purpose) { Role = CrawlerRole.Search };
    private static CrawlerIdentity Answers(string name, string op, string purpose) =>
        new(name, op, true, purpose) { Role = CrawlerRole.AiSearch };
    private static CrawlerIdentity Asked(string name, string op, string purpose, bool mayIgnoreRobots = false) =>
        new(name, op, true, purpose) { Role = CrawlerRole.UserRequested, MayIgnoreRobots = mayIgnoreRobots };
    private static CrawlerIdentity Training(string name, string op, string purpose) =>
        new(name, op, true, purpose) { Role = CrawlerRole.Training };
    private static CrawlerIdentity Control(string name, string op, string purpose) =>
        new(name, op, true, purpose) { Role = CrawlerRole.ControlToken };
    private static CrawlerIdentity Ads(string name, string op, string purpose) =>
        new(name, op, true, purpose) { Role = CrawlerRole.Advertising };

    /// <summary>The crawler behind this user-agent, or null when it is not one we can name.</summary>
    public static CrawlerIdentity? Identify(string? userAgent)
    {
        if (string.IsNullOrWhiteSpace(userAgent)) return null;

        var ua = userAgent.ToLowerInvariant();
        foreach (var (token, identity) in _known)
            if (ua.Contains(token, StringComparison.Ordinal)) return identity;

        return null;
    }

    /// <summary>True when the request came from an AI engine rather than a classic search crawler.</summary>
    public static bool IsAiCrawler(string? userAgent) => Identify(userAgent)?.IsAi == true;

    /// <summary>Every crawler this build can name — used by the report to show zero rows honestly.</summary>
    public static IReadOnlyList<CrawlerIdentity> Known =>
        _known.Select(k => k.Identity).ToList();
}

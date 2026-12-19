namespace Blog.Core.Services;

/// <summary>
/// How many searches one address may run. A reader's search reads the title and the whole text of every
/// published post, several times over to rank the results, and anyone could send as many as they liked:
/// a loop of searches was the cheapest way to keep the database busy. Each address may run
/// <see cref="PerMinute"/> a minute, plenty for a person; past that it is told to wait. Addresses that
/// are the server's own or on a private network are not limited. Pure.
/// </summary>
public static class SearchRateLimit
{
    public const int PerMinute = 30;

    public const string Refusal = "Too many searches from your address. Wait a minute and try again.";

    /// <summary>True for a reader's search: the home page or /search with a non-empty query.</summary>
    public static bool IsSearch(string? method, string? path, string? q, string? search)
    {
        if (!string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase) && !string.Equals(method, "HEAD", StringComparison.OrdinalIgnoreCase)) return false;
        var p = (path ?? "").TrimEnd('/');
        if (p.Length != 0 && !p.Equals("/search", StringComparison.OrdinalIgnoreCase)) return false;
        return !string.IsNullOrWhiteSpace(q) || !string.IsNullOrWhiteSpace(search);
    }

    /// <summary>Whether this address is limited: a public one. Loopback, private and unknown addresses are not.</summary>
    public static bool AppliesTo(string? address) =>
        !string.IsNullOrEmpty(address) && CrawlerVerification.IsCheckableAddress(address);
}

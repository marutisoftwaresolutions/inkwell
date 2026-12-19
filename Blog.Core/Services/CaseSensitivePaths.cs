namespace Blog.Core.Services;

/// <summary>
/// Addresses the lowercase redirect must leave exactly as they arrived. Page addresses are sent to
/// their lowercase form so one page has one URL, but an address that carries a case-sensitive token
/// is destroyed by that: a preview link's token is mixed-case, and lowercasing it made every preview
/// link a 404. A route that puts such a token in its path is listed here (PreviewLinkFlowTests fails
/// when one is added and not listed). Pure.
/// </summary>
public static class CaseSensitivePaths
{
    private static readonly string[] Prefixes = ["/preview/"];

    public static bool Keeps(string? path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        foreach (var prefix in Prefixes)
            if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && path.Length > prefix.Length) return true;
        return false;
    }
}

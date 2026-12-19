namespace Blog.Core.Services;

/// <summary>
/// Accepts a link a person typed (a profile website, a social profile, a roundup entry's site) only when it
/// is an absolute http or https address. Anything else, including <c>javascript:</c>, <c>data:</c> and
/// <c>vbscript:</c>, is refused, because the value ends up in an <c>href</c> on a public page and Razor's
/// encoding does not stop a script scheme. A bare host ("example.com") is read as https. Pure.
/// </summary>
public static class SafeUrl
{
    /// <summary>The normalised http(s) address, or null when the value is empty or not a web address.</summary>
    public static string? HttpOrNull(string? value)
    {
        var v = value?.Trim();
        if (string.IsNullOrEmpty(v)) return null;
        // Control characters and whitespace inside a scheme are how "java\tscript:" slips past a naive check.
        if (v.Any(c => char.IsControl(c) || c == ' ')) return null;
        if (!v.Contains("://", StringComparison.Ordinal) && !v.Contains(':') && v.Contains('.')) v = "https://" + v;
        return Uri.TryCreate(v, UriKind.Absolute, out var u)
               && (u.Scheme == Uri.UriSchemeHttps || u.Scheme == Uri.UriSchemeHttp)
               && !string.IsNullOrEmpty(u.Host)
            ? u.ToString()
            : null;
    }

    /// <summary>True when the value is empty (nothing to link) or a web address.</summary>
    public static bool IsEmptyOrHttp(string? value) => string.IsNullOrWhiteSpace(value) || HttpOrNull(value) is not null;

    public const string Problem = "Enter a web address that starts with https:// (or http://).";
}

namespace Blog.Core.Services;

/// <summary>
/// The home page's meta description, built from what the site says about itself and nothing else.
/// Until 2026-12-13 the view appended "hands-on reviews, side-by-side comparisons, and practical
/// buyer's guides" to every site's description, so a personal journal or a company blog was presented
/// to search engines as a reviews site. The site's own description is used as written; when it is too
/// short to fill a search snippet, the site's own categories are named after it. Pure.
/// </summary>
public static class HomeMetaDescription
{
    /// <summary>A description this long already fills a snippet; nothing is added to it.</summary>
    public const int FullEnough = 110;
    public const int MaxLength = 158;

    public static string Build(string? siteDescription, IEnumerable<string>? categoryNames)
    {
        var description = (siteDescription ?? string.Empty).Trim();
        var names = (categoryNames ?? []).Select(n => (n ?? string.Empty).Trim()).Where(n => n.Length > 0).Take(3).ToList();

        if (description.Length >= FullEnough || names.Count == 0)
            return TextHelper.SmartTruncate(description, MaxLength);

        var topics = "Covering " + Join(names) + ".";
        if (description.Length == 0) return TextHelper.SmartTruncate(topics, MaxLength);

        var sentence = description.TrimEnd('.', ' ') + ". ";
        return TextHelper.SmartTruncate(sentence + topics, MaxLength);
    }

    private static string Join(IReadOnlyList<string> names) => names.Count switch
    {
        1 => names[0],
        2 => names[0] + " and " + names[1],
        _ => string.Join(", ", names.Take(names.Count - 1)) + " and " + names[^1],
    };
}

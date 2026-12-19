namespace Blog.Core.Services;

/// <summary>When a category or tag archive is worth indexing; shared by the sitemap and IndexNow.</summary>
public static class ArchiveIndexing
{
    /// <summary>A tag archive with fewer published posts answers noindex and stays out of the sitemap.</summary>
    public const int MinPostsForIndexableArchive = 3;
}

/// <summary>
/// When a scheduled post goes live there is no save and no request, so a job sends it. These rules say which
/// stretch of time each run covers and what address it sends; they are pure so they can be tested without a clock.
/// </summary>
public static class IndexNowSchedule
{
    /// <summary>A run looks back this far past the previous run's finish, so a post reached while that run was working is not missed.</summary>
    public static readonly TimeSpan Overlap = TimeSpan.FromMinutes(2);

    /// <summary>The furthest back a run looks (first run, or after a failed one). Sending a post twice is harmless; flooding is not.</summary>
    public static readonly TimeSpan MaxLookback = TimeSpan.FromHours(24);

    /// <summary>
    /// The scheduled times a run covers: from just before the previous successful run finished (or
    /// <see cref="MaxLookback"/> when there is none) up to now, never further back than <see cref="MaxLookback"/>.
    /// </summary>
    public static (DateTime From, DateTime To) Window(DateTime nowUtc, DateTime? previousSuccessfulFinishUtc)
    {
        var floor = nowUtc - MaxLookback;
        var from = previousSuccessfulFinishUtc is DateTime last ? last - Overlap : floor;
        if (from < floor) from = floor;
        if (from > nowUtc) from = nowUtc;
        return (from, nowUtc);
    }

    /// <summary>The site address for a run with no request: <c>CanonicalHost</c>, or null when it is not set.</summary>
    public static string? Origin(string? canonicalHost) =>
        string.IsNullOrWhiteSpace(canonicalHost) ? null : PasswordResetTokens.ResolveLinkBase(canonicalHost, "https", "");
}

/// <summary>
/// The addresses that change when a post is published or updated, for an IndexNow submission: the post itself,
/// the home page (it lists the newest posts), every category archive the post appears in (its own categories and
/// their parents, because a parent's archive lists its sub-categories' posts) and every tag archive that is
/// indexable. Before this only the post was submitted, so Bing learnt about archive changes on its next crawl.
/// Only addresses the sitemap would list are returned: a tag below <see cref="ArchiveIndexing.MinPostsForIndexableArchive"/>
/// answers noindex, and submitting it would ask an engine to crawl a page that asks not to be indexed.
/// </summary>
public static class IndexNowUrls
{
    public static IReadOnlyList<string> ForPublishedPost(
        string origin,
        string postSlug,
        IEnumerable<Guid> postCategoryIds,
        IEnumerable<(Guid Id, string Slug, Guid? ParentId)> allCategories,
        IEnumerable<string> postTagSlugs,
        IEnumerable<(string Slug, int PublishedPosts)> publishedTagCounts)
    {
        origin = (origin ?? "").TrimEnd('/');
        var urls = new List<string>();
        if (string.IsNullOrWhiteSpace(origin) || string.IsNullOrWhiteSpace(postSlug)) return urls;

        urls.Add($"{origin}/{postSlug}");
        urls.Add($"{origin}/");

        var byId = allCategories.GroupBy(c => c.Id).ToDictionary(g => g.Key, g => g.First());
        foreach (var id in postCategoryIds)
        {
            // Walk up to the top; the visited set stops a bad ParentId loop.
            var seen = new HashSet<Guid>();
            for (Guid? cur = id; cur is Guid c && seen.Add(c) && byId.TryGetValue(c, out var cat); cur = cat.ParentId)
                if (!string.IsNullOrWhiteSpace(cat.Slug)) urls.Add($"{origin}/category/{cat.Slug}");
        }

        var counts = publishedTagCounts
            .GroupBy(t => t.Slug, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Max(t => t.PublishedPosts), StringComparer.OrdinalIgnoreCase);
        foreach (var slug in postTagSlugs)
            if (!string.IsNullOrWhiteSpace(slug) && counts.TryGetValue(slug, out var n) && n >= ArchiveIndexing.MinPostsForIndexableArchive)
                urls.Add($"{origin}/tag/{slug}");

        return urls.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }
}

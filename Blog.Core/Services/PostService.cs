using Blog.Core.Domain;
using Blog.Core.Interfaces;
using System.Text.RegularExpressions;

namespace Blog.Core.Services;

public class PostService
{
    private readonly IPostRepository _posts;
    private readonly ICategoryRepository _categories;
    private readonly ITagRepository _tags;
    private readonly IRedirectRepository _redirects;

    private static readonly Regex YearInSlug = new(@"\b(20\d{2})\b", RegexOptions.Compiled);

    public PostService(IPostRepository posts, ICategoryRepository categories,
        ITagRepository tags, IRedirectRepository redirects)
    {
        _posts = posts;
        _categories = categories;
        _tags = tags;
        _redirects = redirects;
    }

    /// <param name="tagOwnerId">The account new tags are filed under: the site owner on a self-hosted site, the writer in cloud mode (SiteScopeRules).</param>
    public async Task<(Guid id, string? error)> CreatePostAsync(Post post, List<Guid> categoryIds, List<string> tagNames, Guid tagOwnerId, string userEmail)
    {
        if (string.IsNullOrWhiteSpace(post.Title))
            return (Guid.Empty, "Title is required.");

        if (string.IsNullOrWhiteSpace(post.Slug))
            post.Slug = GenerateSlug(post.Title);

        if (await _posts.SlugExistsAsync(post.Slug))
            post.Slug = $"{post.Slug}-{DateTime.UtcNow.Ticks % 10000}";

        post.PublishedAt = EditorialWorkflow.PublishDate(post.Status, post.ScheduledAt, post.PublishedAt, DateTime.UtcNow);

        if (await UnknownCategoryAsync(categoryIds, tagOwnerId) is { } categoryError) return (Guid.Empty, categoryError);

        var id = await _posts.CreateAsync(post);

        if (categoryIds.Any())
            await _posts.AssignCategoriesAsync(id, categoryIds);

        if (tagNames.Any())
        {
            var tagIds = new List<Guid>();
            foreach (var name in tagNames)
            {
                var tag = await _tags.GetOrCreateAsync(name.Trim(), tagOwnerId);
                tagIds.Add(tag.Id);
            }
            await _posts.AssignTagsAsync(id, tagIds);
        }

        return (id, null);
    }

    /// <param name="tagOwnerId">The account new tags are filed under (see CreatePostAsync).</param>
    public async Task<string?> UpdatePostAsync(Post post, List<Guid> categoryIds, List<string> tagNames, Guid tagOwnerId, string userEmail)
    {
        var existing = await _posts.GetByIdAsync(post.Id);
        if (existing == null) return "Post not found.";

        if (string.IsNullOrWhiteSpace(post.Slug))
            post.Slug = GenerateSlug(post.Title);

        if (await _posts.SlugExistsAsync(post.Slug, post.Id))
            return "Slug already in use by another post.";

        if (await UnknownCategoryAsync(categoryIds, tagOwnerId) is { } categoryError) return categoryError;

        // A published post keeps the date it already had when the form sends none; other states keep what the form sent.
        post.PublishedAt = EditorialWorkflow.PublishDate(post.Status, post.ScheduledAt,
            post.Status == PostStatus.Published ? post.PublishedAt ?? existing.PublishedAt : post.PublishedAt, DateTime.UtcNow);

        post.AuthorId = existing.AuthorId;
        post.CreatedAt = existing.CreatedAt;
        post.ViewCount = existing.ViewCount;
        post.CommentCount = existing.CommentCount;

        // Auto-update year in slug when PublishedAt, LastVerifiedAt, or NextReviewAt changes,
        // and create a redirect from the old slug to the new one.
        var oldSlug = existing.Slug;
        var slugYearMatch = YearInSlug.Match(post.Slug);
        if (slugYearMatch.Success)
        {
            // Determine the best year: prefer PublishedAt, fall back to LastVerifiedAt
            var primaryDate = post.PublishedAt ?? post.LastVerifiedAt;
            if (primaryDate.HasValue)
            {
                var newYear = primaryDate.Value.Year.ToString();
                var oldYear = slugYearMatch.Value;
                if (newYear != oldYear)
                {
                    var updatedSlug = YearInSlug.Replace(post.Slug, newYear, 1);
                    // Only switch if the new slug isn't already taken by another post
                    if (!await _posts.SlugExistsAsync(updatedSlug, post.Id))
                    {
                        post.Slug = updatedSlug;
                        await _redirects.UpsertAsync($"/{oldSlug}", $"/{updatedSlug}");
                    }
                }
            }
        }

        // If the slug itself changed (manually or via year update), create a redirect
        if (oldSlug != post.Slug && !YearInSlug.IsMatch(oldSlug))
            await _redirects.UpsertAsync($"/{oldSlug}", $"/{post.Slug}");

        await _posts.UpdateAsync(post);
        await _posts.AssignCategoriesAsync(post.Id, categoryIds);

        var tagIds = new List<Guid>();
        foreach (var name in tagNames)
        {
            var tag = await _tags.GetOrCreateAsync(name.Trim(), tagOwnerId);
            tagIds.Add(tag.Id);
        }
        await _posts.AssignTagsAsync(post.Id, tagIds);

        return null;
    }

    /// <summary>The message to show when a category id is not one of the site's categories; null when all are known.</summary>
    /// <remarks>
    /// Checked before anything is written. An unknown id used to fail the save halfway: the post's categories were
    /// already removed when the insert hit the foreign key, so the post was left with none and the request was a 500.
    /// It also keeps a writer from filing a post under another site's category in cloud mode.
    /// </remarks>
    private async Task<string?> UnknownCategoryAsync(List<Guid> categoryIds, Guid ownerId)
    {
        if (categoryIds.Count == 0) return null;
        var known = (await _categories.GetAllAsync(ownerId)).Select(c => c.Id).ToHashSet();
        return categoryIds.All(known.Contains)
            ? null
            : "One of the chosen categories does not exist. Reload the page and choose the categories again.";
    }

    public async Task<string?> PublishPostAsync(Guid id, Guid userId, string userEmail)
    {
        var post = await _posts.GetByIdAsync(id);
        if (post == null) return "Post not found.";

        post.Status = PostStatus.Published;
        post.PublishedAt ??= DateTime.UtcNow;
        await _posts.UpdateAsync(post);

        return null;
    }

    private static string GenerateSlug(string title)
    {
        var slug = title.ToLowerInvariant().Replace("_", "-");
        slug = System.Text.RegularExpressions.Regex.Replace(slug, @"[^a-z0-9\s-]", "");
        slug = System.Text.RegularExpressions.Regex.Replace(slug, @"\s+", "-");
        slug = System.Text.RegularExpressions.Regex.Replace(slug, @"-+", "-");
        return slug.Trim('-');
    }
}

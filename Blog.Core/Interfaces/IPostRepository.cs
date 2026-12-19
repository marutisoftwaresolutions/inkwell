using Blog.Core.Domain;

namespace Blog.Core.Interfaces;

public class PagedResult<T>
{
    public List<T> Items { get; set; } = new();
    public int TotalItems { get; set; }
    public int Page { get; set; }
    public int PageSize { get; set; }
    public int TotalPages => (int)Math.Ceiling((double)TotalItems / PageSize);
}

public class PostFilter
{
    public string? Search { get; set; }
    public Guid? CategoryId { get; set; }
    public Guid? TagId { get; set; }
    public List<string> Categories { get; set; } = new();
    public List<string> Tags { get; set; } = new();
    public Guid? AuthorId { get; set; }
    public PostStatus? Status { get; set; }
    /// <summary>
    /// A list of published posts leaves unlisted ones out, because that is what every public list wants.
    /// The Desk sets this to see them too.
    /// </summary>
    public bool IncludeUnlisted { get; set; }
    /// <summary>
    /// With a search, order by how well each post matches (phrase in the title, words in the title, the
    /// description, then the body) before date. The reader's search sets it; the Desk keeps newest first.
    /// </summary>
    public bool RankBySearch { get; set; }
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 20;
    /// <summary>
    /// How much of each post to load. Listing pages show a title, an excerpt and a picture, never the article, and
    /// the sitemap needs only addresses and dates; until 2026-12-13 both loaded every column of every post, the
    /// whole article twice over (HTML and Markdown) included, 5,000 at a time for the sitemap.
    /// </summary>
    public PostColumns Columns { get; set; } = PostColumns.All;
}

public enum PostColumns
{
    /// <summary>Every column. The feed, llms-full.txt, the Desk and anything that renders or exports the article.</summary>
    All,
    /// <summary>Everything but the article itself (HTML and Markdown): listing pages and archives.</summary>
    WithoutBody,
    /// <summary>Id, slug, title, dates and pictures only, with no comment count, categories or tags: the sitemap.</summary>
    UrlsOnly,
}

public interface IPostRepository
{
    /// <summary>
    /// Claims the one newsletter draft a post ever gets: true for the first caller, false for every later one,
    /// and false for a post that does not exist. Atomic, so two publishers cannot both claim it.
    /// </summary>
    Task<bool> TryMarkNewsletterDraftedAsync(Guid postId);
    /// <summary>Gives the claim back when the draft could not be created after all.</summary>
    Task ClearNewsletterDraftedAsync(Guid postId);
    Task<PagedResult<Post>> GetPostsAsync(PostFilter filter);
    Task<Post?> GetByIdAsync(Guid id, Guid? authorId = null);

    /// <summary>
    /// Posts that went or go live, or carry a planned date, between two UTC instants: the content calendar's month
    /// (ContentCalendar). Only the columns it shows. <paramref name="authorId"/> scopes to one owner (cloud mode).
    /// </summary>
    Task<IReadOnlyList<Blog.Core.Services.ContentCalendar.Source>> GetCalendarAsync(DateTime fromUtc, DateTime toUtc, Guid? authorId = null);

    /// <summary>
    /// Scheduled posts whose time arrived in the window (fromUtc, toUtc]. They go live on read, not
    /// through a save, so this is how the webhook job notices them. Title, slug and dates only.
    /// </summary>
    Task<IReadOnlyList<Post>> GetScheduledReachedAsync(DateTime fromUtc, DateTime toUtc);

    /// <summary>
    /// Writes only the editorial-workflow fields: status, the reviewer's note, when review was requested
    /// and (when publishing) the publish time if the post has none yet.
    /// </summary>
    Task SetWorkflowAsync(Guid id, PostStatus status, string? reviewNote, DateTime? reviewRequestedAt, DateTime? publishedAt);

    /// <summary>Posts waiting for review, oldest submission first, with their author's name.</summary>
    Task<IReadOnlyList<Post>> GetReviewQueueAsync(int take, Guid? authorId = null);
    Task<Post?> GetBySlugAsync(string slug, Guid? authorId = null);
    Task<Guid> CreateAsync(Post post);
    Task UpdateAsync(Post post);
    Task DeleteAsync(Guid id, Guid? authorId = null);
    /// <summary>Adds beacon-counted views to published posts (ADR-0014): one statement per post in the batch, on one connection.</summary>
    Task<int> AddViewCountsAsync(IReadOnlyList<Blog.Core.Services.PostViewCount> counts);
    Task<bool> SlugExistsAsync(string slug, Guid? excludeId = null);
    Task<int> GetTotalCountAsync(PostStatus? status = null, Guid? authorId = null);
    /// <summary>
    /// The published, listed posts readers have opened most, most-read first (ties: newest first). Only the
    /// columns a short list shows: id, title, slug, feature image, dates and the count.
    /// </summary>
    Task<List<Post>> GetMostReadAsync(int count, Guid? authorId = null);
    Task<List<Post>> GetRecentPostsAsync(int count = 5, Guid? authorId = null);
    Task AssignCategoriesAsync(Guid postId, List<Guid> categoryIds);
    Task AssignTagsAsync(Guid postId, List<Guid> tagIds);
    Task<List<Post>> GetRelatedPostsAsync(Guid postId, List<Guid> categoryIds, List<Guid> tagIds, int count = 3);
}

using System.Text;
using System.Text.Json;
using Blog.Core.Interfaces;

namespace Blog.Web.Services;

/// <summary>
/// Submits changed URLs to the IndexNow protocol (https://www.indexnow.org) so participating
/// search engines (Bing, Yandex, Seznam, Naver) re-crawl within minutes instead of days.
/// Best-effort and non-throwing: any failure is logged and swallowed so it never blocks a publish.
/// Reads the per-tenant key/enabled flag from the site settings; a disabled flag or empty key = no-op.
/// </summary>
public sealed class IndexNowService
{
    private const string Endpoint = "https://api.indexnow.org/indexnow";

    private readonly HttpClient _http;
    private readonly ISettingRepository _settings;
    private readonly IUserRepository _users;
    private readonly ILogger<IndexNowService> _log;
    private readonly ICategoryRepository _categories;
    private readonly ITagRepository _tags;
    private readonly SiteScope _scope;
    private readonly IConfiguration _config;

    public IndexNowService(HttpClient http, ISettingRepository settings, IUserRepository users, ILogger<IndexNowService> log,
        ICategoryRepository categories, ITagRepository tags, SiteScope scope, IConfiguration config)
    {
        _http = http;
        _settings = settings;
        _users = users;
        _log = log;
        _categories = categories;
        _tags = tags;
        _scope = scope;
        _config = config;
    }

    /// <summary>
    /// The site address submitted URLs are built on: <c>CanonicalHost</c> when it is set (the address the scheduled
    /// job uses too), otherwise the address the request came in on. A request's Host header is chosen by whoever sent
    /// it, so it is only the fallback for a site that has not been told its own address.
    /// </summary>
    public string SiteOrigin(HttpContext context) =>
        Blog.Core.Services.IndexNowSchedule.Origin(_config["CanonicalHost"])
        ?? $"{context.Request.Scheme}://{context.Request.Host}{context.Request.PathBase}";

    /// <summary>Submit one absolute URL (e.g. https://host/slug). Safe to call unconditionally.</summary>
    public Task SubmitAsync(string absoluteUrl) => SubmitAsync(new[] { absoluteUrl });

    /// <summary>
    /// Submit a published post together with the pages that list it: the home page, its category archives (with
    /// their parents) and its indexable tag archives (<see cref="Blog.Core.Services.IndexNowUrls"/>). Does nothing
    /// for a post readers cannot see (a scheduled post counts once its time is reached). <paramref name="before"/>
    /// is the post as it was before an edit: the categories and tags it was taken out of are sent too, because
    /// those archives just lost it. Never throws; if the taxonomy cannot be read, the post alone is sent.
    /// </summary>
    public async Task SubmitPostAsync(string origin, Blog.Core.Domain.Post? post, Blog.Core.Domain.Post? before = null)
    {
        if (post is null || string.IsNullOrEmpty(post.Slug)
            || !Blog.Core.Services.EditorialWorkflow.IsLive(post.Status, post.ScheduledAt, DateTime.UtcNow)) return;
        if (!await IsEnabledAsync()) return;   // no taxonomy reads on a site with IndexNow off
        IReadOnlyList<string> urls;
        try
        {
            var owner = await _scope.TaxonomyOwnerAsync(post.AuthorId);
            var categories = await _categories.GetAllAsync(owner);
            var tagCounts = await _tags.GetPublicAsync(owner);
            var earlier = before is null ? new Blog.Core.Domain.Post() : before;
            urls = Blog.Core.Services.IndexNowUrls.ForPublishedPost(origin, post.Slug,
                post.Categories.Concat(earlier.Categories).Select(c => c.Id),
                categories.Select(c => (c.Id, c.Slug, c.ParentId)),
                post.Tags.Concat(earlier.Tags).Select(t => t.Slug),
                tagCounts.Select(t => (t.Slug, t.PostCount)));
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "IndexNow: archive addresses for {Slug} could not be worked out; sending the post only.", post.Slug);
            urls = new[] { $"{origin.TrimEnd('/')}/{post.Slug}" };
        }
        await SubmitAsync(urls);
    }

    /// <summary>True when IndexNow is switched on with a key in the site's settings. False on any failure.</summary>
    public async Task<bool> IsEnabledAsync()
    {
        try
        {
            var admin = await _users.GetFirstAdminAsync();
            if (admin is null) return false;
            var s = await _settings.GetSettingsAsync(admin.Id);
            return s.IndexNowEnabled && !string.IsNullOrWhiteSpace(s.IndexNowApiKey);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "IndexNow: settings could not be read (non-fatal)");
            return false;
        }
    }

    public async Task SubmitAsync(IEnumerable<string> absoluteUrls)
    {
        try
        {
            var urls = absoluteUrls?.Where(u => !string.IsNullOrWhiteSpace(u)).Distinct().ToList();
            if (urls is null || urls.Count == 0) return;

            var admin = await _users.GetFirstAdminAsync();
            if (admin is null) return;

            var s = await _settings.GetSettingsAsync(admin.Id);
            if (!s.IndexNowEnabled || string.IsNullOrWhiteSpace(s.IndexNowApiKey)) return;

            if (!Uri.TryCreate(urls[0], UriKind.Absolute, out var first)) return;
            var host = first.Host;
            var key = s.IndexNowApiKey.Trim();

            var payload = new
            {
                host,
                key,
                keyLocation = $"{first.Scheme}://{host}/{key}.txt",
                urlList = urls
            };

            using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
            using var resp = await _http.PostAsync(Endpoint, content);
            _log.LogInformation("IndexNow submitted {Count} URL(s) to {Host} -> HTTP {Code}", urls.Count, host, (int)resp.StatusCode);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "IndexNow submission failed (non-fatal)");
        }
    }
}

using Blog.Core.Interfaces;
using Blog.Core.Services;
using Blog.Web.Services;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;
using System.Text;
using System.Text.RegularExpressions;

namespace Blog.Web.Controllers;

public class BlogController : Controller
{
    private readonly Blog.Web.Services.Webhooks.WebhookPublisher _webhooks;
    private readonly IPostRepository _posts;
    private readonly IPageRepository _pages;
    private readonly ICategoryRepository _categories;
    private readonly ITagRepository _tags;
    private readonly ISeriesRepository _series;
    private readonly ICommentRepository _comments;
    private readonly ISettingRepository _settings;
    private readonly ICustomThemeSettingRepository _themeSettings;
    private readonly ITenantContext _tenantContext;
    private readonly IUserRepository _users;
    private readonly IRedirectRepository _redirects;
    private readonly ReCaptchaService _recaptcha;
    private readonly Blog.Web.Services.CommentFormTokenService _commentToken;
    private readonly Blog.Web.Services.Security.IpFirewallService _firewall;
    private readonly ILogger<BlogController> _log;
    private readonly Blog.Web.Services.PreviewLinkService _previewLinks;
    private readonly Microsoft.AspNetCore.Antiforgery.IAntiforgery _antiforgery;

    public BlogController(IPostRepository posts, IPageRepository pages, ICategoryRepository categories,
        ITagRepository tags, ISeriesRepository series, ICommentRepository comments, ISettingRepository settings,
        ICustomThemeSettingRepository themeSettings, ITenantContext tenantContext, IUserRepository users,
        IRedirectRepository redirects, ReCaptchaService recaptcha,
        Blog.Web.Services.CommentFormTokenService commentToken,
        Blog.Web.Services.Security.IpFirewallService firewall,
        ILogger<BlogController> log,
        Blog.Web.Services.PreviewLinkService previewLinks,
        Blog.Web.Services.Webhooks.WebhookPublisher webhooks,
        Microsoft.AspNetCore.Antiforgery.IAntiforgery antiforgery)
    {
        _antiforgery = antiforgery;
        _webhooks = webhooks;
        _previewLinks = previewLinks;
        _commentToken = commentToken;
        _firewall = firewall;
        _log = log;
        _posts = posts;
        _pages = pages;
        _categories = categories;
        _tags = tags;
        _series = series;
        _comments = comments;
        _settings = settings;
        _themeSettings = themeSettings;
        _tenantContext = tenantContext;
        _users = users;
        _redirects = redirects;
        _recaptcha = recaptcha;
    }

    /// <summary>Gets the owner user ID for data scoping — uses tenant context if resolved, else falls back to primary site owner (first admin).</summary>
    private async Task<Guid> GetOwnerUserIdAsync(IUserRepository userRepo)
    {
        if (_tenantContext.IsCloudMode)
        {
            if (_tenantContext.IsResolved)
                return _tenantContext.UserId;

            var raw = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (Guid.TryParse(raw, out var id))
                return id;
        }

        var admin = await userRepo.GetFirstAdminAsync();
        return admin?.Id ?? Guid.Empty;
    }

    [HttpGet("")]
    [CanonicalListingQuery]
    public async Task<IActionResult> Index([FromQuery] string? search, [FromQuery] string? category, [FromQuery] string? tags, int page = 1)
    {
        // Home-feed filter URLs (/?tags=x, /?category=y) duplicate the canonical /tag/{slug} and
        // /category/{slug} archives, and were being indexed in their own right — Search Console
        // 2026-08-15 shows ~45 such URLs drawing ~1,400 impressions. Consolidate the single-value
        // case onto the clean route with a 301 so the equity lands on one URL; multi-value
        // combinations collapse the same way (below).
        if (string.IsNullOrWhiteSpace(search))
        {
            // Multi-value combinations collapse onto one archive too (ADR-0038): they were an unbounded,
            // noindex URL tree that AI crawlers walked millions of times. The chips no longer link to them;
            // this answers the ones already in crawler queues and in old links.
            if (ListingQuery.CollapseFacets(category, tags) is { } collapsed)
                return RedirectPermanent(collapsed);

            var suffix = page > 1 ? $"?page={page}" : "";
            if (string.IsNullOrWhiteSpace(category) && TrySingleSlug(tags, out var tagSlug))
                return RedirectPermanent($"/tag/{tagSlug}{suffix}");
            if (string.IsNullOrWhiteSpace(tags) && TrySingleSlug(category, out var categorySlug))
                return RedirectPermanent($"/category/{categorySlug}{suffix}");
        }

        var ownerId = await GetOwnerUserIdAsync(_users);
        // Site-wide settings come from Guid.Empty in Self-Hosted mode; per-user in Cloud
        var settingsId = ownerId;
        var userSettings = await _settings.GetSettingsAsync(settingsId);
        var pageSize = userSettings.PostsPerPage;

        var filter = new Blog.Core.Interfaces.PostFilter
        {
            Search = search,
            RankBySearch = true,   // a reader searching wants the best match first, not the newest
            Status = Blog.Core.Domain.PostStatus.Published,
            AuthorId = Blog.Core.Services.SiteScopeRules.ListingAuthor(_tenantContext.IsCloudMode, ownerId),
            Page = page,
            PageSize = pageSize
        };

        ViewBag.OwnerId = settingsId;

        if (!string.IsNullOrWhiteSpace(category))
        {
            filter.Categories = category.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()).ToList();
        }

        if (!string.IsNullOrWhiteSpace(tags))
        {
            filter.Tags = tags.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()).ToList();
        }

        filter.Columns = PostColumns.WithoutBody;   // cards show an excerpt, never the article
        var result = await _posts.GetPostsAsync(filter);
        // A page past the last one is not a page: answering 200 with an empty listing gave crawlers an
        // unbounded run of URLs (/?page=2 … /?page=99999). Page 1 always renders, empty or not.
        if (ListingQuery.IsPastLastPage(page, result.TotalItems, pageSize)) return NotFound();

        ViewBag.SiteName = userSettings.SiteName;
        ViewBag.Tagline = userSettings.SiteDescription;
        ViewBag.SelectedCategories = filter.Categories;
        ViewBag.SelectedTags = filter.Tags;
        ViewBag.SearchTerm = search;

        await PopulateListingChromeAsync(ownerId);

        ViewBag.CurrentPage = page;
        // Filtered / paginated / search variants of the home feed duplicate the canonical archive pages —
        // keep them out of the index (but let crawlers follow the links).
        if (page > 1 || !string.IsNullOrWhiteSpace(search) || !string.IsNullOrWhiteSpace(category) || !string.IsNullOrWhiteSpace(tags))
            ViewData["Robots"] = "noindex,follow";

        // Explicit view name so this renders correctly when reused by the Search action (whose action name differs).
        return View("Index", result);
    }

    /// <summary>
    /// Everything the shared listing view needs beyond the posts themselves: filter chips, the
    /// popular-posts sidebar, and the tenant's configured layout. The home feed and the category/tag
    /// archives all render the same view, so they must all populate this — otherwise an archive
    /// silently loses its chips and falls back to the default layout, which became visible once
    /// single-value filter URLs started redirecting to the archives.
    /// </summary>
    private async Task PopulateListingChromeAsync(Guid ownerId)
    {
        ViewBag.Categories = await _categories.GetPublicAsync(ownerId);
        ViewBag.Tags = await _tags.GetPublicAsync(ownerId);

        // The four posts readers open most. (This used to take the four newest and sort those four by views, so an
        // older post that everybody reads could never appear.)
        ViewBag.PopularPosts = await _posts.GetMostReadAsync(4, Blog.Core.Services.SiteScopeRules.ListingAuthor(_tenantContext.IsCloudMode, ownerId));

        // Layout variant
        var settingsList = await _themeSettings.GetAllAsync(ownerId);
        ViewBag.LayoutIndex = settingsList.FirstOrDefault(s => s.SettingKey == "layout-index")?.EffectiveValue ?? "Neutral";
        ViewBag.LayoutPostCard = settingsList.FirstOrDefault(s => s.SettingKey == "layout-postcard")?.EffectiveValue ?? "Neutral";
    }

    /// <summary>
    /// A tag/category archive is worth indexing only once it has real depth; below this it is a thin,
    /// duplicative page. Used by both the archive action and sitemap generation so the two can never
    /// disagree (submitting a noindex URL in a sitemap is a contradictory signal).
    /// </summary>
    private const int MinPostsForIndexableArchive = Blog.Core.Services.ArchiveIndexing.MinPostsForIndexableArchive;

    // Matches exactly one well-formed slug. Anything else — several values, uppercase, a scheme, a
    // slash, an encoded character — is left alone, so a crafted query string can never be turned
    // into an arbitrary redirect target.
    private static readonly Regex _slugPattern =
        new(@"^[a-z0-9][a-z0-9-]{0,99}$", RegexOptions.Compiled);

    private static bool TrySingleSlug(string? raw, out string slug)
    {
        slug = "";
        if (string.IsNullOrWhiteSpace(raw)) return false;

        var parts = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length != 1) return false;

        var candidate = parts[0].ToLowerInvariant();
        if (!_slugPattern.IsMatch(candidate)) return false;

        slug = candidate;
        return true;
    }

    // Dedicated search route — backs the WebSite SearchAction (sitelinks search box). Reuses the
    // home listing with the search filter applied; results are noindex,follow (set by Index).
    [HttpGet("search")]
    [CanonicalListingQuery]
    // Also accepts "search": every listing layout builds its pager as "?page=N&search=…" (the home
    // feed's parameter), so on /search page 2 onwards used to arrive without "q" and list every post.
    // Results pages are noindex, so a second name for the same query costs nothing.
    public Task<IActionResult> Search([FromQuery] string? q, [FromQuery] string? search, int page = 1) =>
        Index(string.IsNullOrWhiteSpace(q) ? search : q, null, null, page);

    [HttpGet("category/{slug}")]
    [CanonicalListingQuery]
    public async Task<IActionResult> Category(string slug, int page = 1)
    {
        var ownerId = await GetOwnerUserIdAsync(_users);
        var settings = await _settings.GetSettingsAsync(ownerId);
        ViewBag.OwnerId = ownerId;

        // Same rule as the tag archive: an unknown category is a 404, not a 200 shell.
        var categoryEntity = await _categories.GetBySlugAsync(slug, ownerId);
        if (categoryEntity is null) return NotFound();

        // A parent's page also lists the posts of the categories beneath it. A lookup failure falls back to the category alone.
        var archiveSlugs = new List<string> { slug };
        try
        {
            var allCategories = await _categories.GetAllAsync(ownerId);
            var beneath = Blog.Core.Services.CategoryTree.DescendantIds(allCategories, categoryEntity.Id);
            archiveSlugs.AddRange(allCategories.Where(c => beneath.Contains(c.Id)).Select(c => c.Slug));
            ViewBag.CategoryPath = Blog.Core.Services.CategoryTree.Path(allCategories, categoryEntity.Id);
            ViewBag.Subcategories = allCategories.Where(c => c.ParentId == categoryEntity.Id).OrderBy(c => c.Name).ToList();
        }
        catch { /* the archive still renders for the category itself */ }

        var posts = await _posts.GetPostsAsync(new PostFilter
        {
            Categories = archiveSlugs,
            Columns = PostColumns.WithoutBody,
            Page = page,
            PageSize = settings.PostsPerPage,
            Status = Blog.Core.Domain.PostStatus.Published,
            AuthorId = Blog.Core.Services.SiteScopeRules.ListingAuthor(_tenantContext.IsCloudMode, ownerId)
        });
        if (ListingQuery.IsPastLastPage(page, posts.TotalItems, settings.PostsPerPage)) return NotFound();

        ViewBag.CurrentCategory = slug;
        // Same as the tag archive: seed the chip state so multi-select keeps working from here.
        ViewBag.SelectedCategories = new List<string> { slug };
        await PopulateListingChromeAsync(ownerId);
        ViewBag.CurrentPage = page;
        ViewBag.Settings = settings;
        ViewBag.SiteName = settings.SiteName;
        ViewBag.Tagline = settings.SiteDescription;

        var categoryName = categoryEntity.Name;
        ViewData["Title"] = $"{categoryName} – {settings.SiteName}";
        // The author's description, when there is one, is the meta description and (first page only) the visible
        // introduction; without one the page is exactly what it was.
        ViewData["Description"] = Blog.Core.Services.ArchiveIntro.ToMetaDescription(categoryEntity.Description)
            ?? $"Articles about {categoryName} on {settings.SiteName}.";
        if (page <= 1) ViewBag.ArchiveIntroHtml = Blog.Core.Services.ArchiveIntro.ToHtml(categoryEntity.Description);
        ViewBag.ArchiveKind = "Category"; ViewBag.ArchiveHeading = categoryName;   // the page's one h1 (Index.cshtml)

        // Category page 1 is indexable; deeper pages are near-duplicates → noindex,follow.
        if (page > 1) ViewData["Robots"] = "noindex,follow";

        return View("Index", posts);
    }

    [HttpGet("tag/{slug}")]
    [CanonicalListingQuery]
    public async Task<IActionResult> Tag(string slug, int page = 1)
    {
        var ownerId = await GetOwnerUserIdAsync(_users);
        var settings = await _settings.GetSettingsAsync(ownerId);
        ViewBag.OwnerId = ownerId;

        // A tag that does not exist is a 404, not an empty archive titled with the raw slug.
        // Without this, every invented /tag/{anything} answered 200 — an unbounded soft-404
        // surface that burns crawl budget. /author/{slug} already resolves this way.
        var tagEntity = await _tags.GetBySlugAsync(slug, ownerId);
        if (tagEntity is null) return NotFound();

        var posts = await _posts.GetPostsAsync(new PostFilter
        {
            Tags = new List<string> { slug },
            Columns = PostColumns.WithoutBody,
            Page = page,
            PageSize = settings.PostsPerPage,
            Status = Blog.Core.Domain.PostStatus.Published,
            AuthorId = Blog.Core.Services.SiteScopeRules.ListingAuthor(_tenantContext.IsCloudMode, ownerId)
        });
        if (ListingQuery.IsPastLastPage(page, posts.TotalItems, settings.PostsPerPage)) return NotFound();

        ViewBag.CurrentTag = slug;
        // The filter chips build their links from SelectedTags. Now that /?tags={slug} 301s here,
        // this archive must seed that state or the chip would render inactive and selecting a second
        // tag would silently drop this one (that combination correctly goes back to the home feed).
        ViewBag.SelectedTags = new List<string> { slug };
        await PopulateListingChromeAsync(ownerId);
        ViewBag.CurrentPage = page;
        ViewBag.Settings = settings;
        ViewBag.SiteName = settings.SiteName;
        ViewBag.Tagline = settings.SiteDescription;

        var tagName = tagEntity.Name;
        ViewData["Title"] = $"{tagName} – {settings.SiteName}";
        ViewData["Description"] = Blog.Core.Services.ArchiveIntro.ToMetaDescription(tagEntity.Description)
            ?? $"Posts tagged {tagName} on {settings.SiteName}.";
        if (page <= 1) ViewBag.ArchiveIntroHtml = Blog.Core.Services.ArchiveIntro.ToHtml(tagEntity.Description);
        ViewBag.ArchiveKind = "Tag"; ViewBag.ArchiveHeading = tagName;             // the page's one h1 (Index.cshtml)

        // A thin tag archive is duplicative and stays out of the index, but one with real depth is a
        // legitimate topic page — and the /?tags={slug} equivalents were already ranking (e.g.
        // /?tags=cloud-based-ehr at avg position 12.5), so the demand for these listings is real.
        // Deeper pages are near-duplicates regardless.
        if (page > 1 || posts.TotalItems < MinPostsForIndexableArchive)
            ViewData["Robots"] = "noindex,follow";

        return View("Index", posts);
    }

    // Series index — lists every series (ordered post collections / multi-part guides).
    [HttpGet("series")]
    [CanonicalListingQuery]
    public async Task<IActionResult> SeriesIndex()
    {
        var ownerId = await GetOwnerUserIdAsync(_users);
        var settings = await _settings.GetSettingsAsync(ownerId);
        ViewBag.OwnerId = ownerId;
        ViewBag.SiteName = settings.SiteName;
        ViewBag.Tagline = settings.SiteDescription;

        // Only surface series that actually have at least one published post.
        var all = await _series.GetAllAsync(ownerId);
        var series = all.Where(s => s.PostCount > 0).ToList();
        // Sidebar boxes and the index layout: Classic and Neutral show the series on the listing grid (2026-12-13).
        await PopulateListingChromeAsync(ownerId);

        ViewData["Title"] = $"Series – {settings.SiteName}";
        ViewData["Description"] = $"Multi-part guides and article series on {settings.SiteName}.";
        return View("SeriesIndex", series);
    }

    // A single series reading page — its posts in the author-defined order.
    [HttpGet("series/{slug}")]
    [CanonicalListingQuery]
    public async Task<IActionResult> Series(string slug)
    {
        var ownerId = await GetOwnerUserIdAsync(_users);
        var series = await _series.GetBySlugAsync(slug, ownerId);
        if (series == null) return NotFound();

        var settings = await _settings.GetSettingsAsync(ownerId);
        ViewBag.OwnerId = ownerId;
        ViewBag.SiteName = settings.SiteName;
        ViewBag.Tagline = settings.SiteDescription;

        var posts = await _series.GetPostsAsync(series.Id, publishedOnly: true);
        // An empty series has no useful content — treat as not found so it never ships a blank page.
        if (posts.Count == 0) return NotFound();

        ViewBag.SeriesPosts = posts;
        // Sidebar boxes and the index layout: Classic and Neutral show the series on the listing grid (2026-12-13).
        await PopulateListingChromeAsync(ownerId);
        ViewData["Title"] = $"{series.Title} – {settings.SiteName}";
        ViewData["Description"] = !string.IsNullOrWhiteSpace(series.Description)
            ? Blog.Core.Services.TextHelper.SmartTruncate(series.Description, 158)
            : $"A {posts.Count}-part series on {settings.SiteName}.";
        return View("Series", series);
    }

    // Author E-E-A-T page — establishes authorship/expertise for Google & AI answer engines
    // via Person structured data, and lists the author's published work.
    [HttpGet("author/{slug}")]
    [CanonicalListingQuery]
    public async Task<IActionResult> Author(string slug, int page = 1)
    {
        var author = await _users.GetBySlugAsync(slug);
        if (author == null) return NotFound();

        var ownerId = await GetOwnerUserIdAsync(_users);
        var settings = await _settings.GetSettingsAsync(ownerId);

        var posts = await _posts.GetPostsAsync(new PostFilter
        {
            AuthorId = author.Id,
            Columns = PostColumns.WithoutBody,
            Status = Blog.Core.Domain.PostStatus.Published,
            Page = page,
            PageSize = settings.PostsPerPage
        });

        // Avoid thin/empty author pages (and cross-tenant authors with no posts here) — 404 if nothing published.
        if (posts.TotalItems == 0) return NotFound();
        if (ListingQuery.IsPastLastPage(page, posts.TotalItems, settings.PostsPerPage)) return NotFound();

        // Categories, tags, popular posts and the index layout: in the Classic and Neutral layouts the author page
        // uses the home page's column and sidebar (2026-12-13).
        await PopulateListingChromeAsync(ownerId);
        ViewBag.Author = author;
        ViewBag.SiteName = settings.SiteName;
        ViewBag.SiteLogoUrl = settings.SiteLogoUrl;
        ViewBag.CurrentPage = page;
        ViewBag.OwnerId = ownerId;

        return View("Author", posts);
    }

    [HttpGet("posts/{slug}")]
    public IActionResult PostRedirect(string slug) => RedirectPermanent($"/{slug}");

    /// <summary>
    /// A post as Markdown, for clients that want the text without the page around it (AI agents,
    /// command-line readers): the same address with ".md" added. Published posts only, exactly what a
    /// reader sees. Marked noindex with the page as its canonical, so search engines keep one copy.
    /// </summary>
    [HttpGet("{slug}.md")]
    public async Task<IActionResult> PostAsMarkdown(string slug)
    {
        var post = await _posts.GetBySlugAsync(slug);
        if (post == null || (post.Status != Blog.Core.Domain.PostStatus.Published && !(post.Status == Blog.Core.Domain.PostStatus.Scheduled && post.ScheduledAt <= DateTime.UtcNow)))
            return NotFound();
        Response.Headers["X-Robots-Tag"] = "noindex";
        return await MarkdownOfAsync(post);
    }

    private async Task<IActionResult> MarkdownOfAsync(Blog.Core.Domain.Post post)
    {
        var canonical = $"{Request.Scheme}://{Request.Host}/{post.Slug}";
        string? siteName = null;
        try { siteName = (await _settings.GetSettingsAsync(await GetOwnerUserIdAsync(_users))).SiteName; }
        catch { /* the text is complete without the site's name */ }

        // Revalidated like the page: unchanged text costs a 304, not a transfer.
        var etag = Blog.Core.Services.HttpCacheValidation.WeakETag(post.Id, post.UpdatedAt, "md", siteName, typeof(Program).Assembly.GetName().Version?.ToString());
        var lastModified = Blog.Core.Services.HttpCacheValidation.ToHttpDate(new[] { post.UpdatedAt, post.PublishedAt ?? DateTime.MinValue }.Max());
        Response.Headers.ETag = etag;
        Response.Headers.LastModified = lastModified.ToString("R");
        Response.Headers.CacheControl = "no-cache";
        Response.Headers.Vary = "Accept";
        Response.Headers.Link = $"<{canonical}>; rel=\"canonical\"";
        if (Blog.Core.Services.HttpCacheValidation.IsFresh(Request.Headers.IfNoneMatch.ToString(), etag, Request.Headers.IfModifiedSince.ToString(), lastModified))
            return StatusCode(StatusCodes.Status304NotModified);

        return Content(Blog.Core.Services.PostMarkdown.Build(post, canonical, siteName, post.AuthorName), Blog.Core.Services.PostMarkdown.ContentType);
    }

    [HttpGet("{slug}")]
    public async Task<IActionResult> Post(string slug)
    {
        var ownerId = await GetOwnerUserIdAsync(_users);

        // Check if it's a page first
        var page = await _pages.GetBySlugAsync(slug);
        if (page != null)
        {
            // Custom fields shown to readers (ADR-0025); optional, so a settings failure only hides them.
            try { var ps = await _settings.GetSettingsAsync(ownerId); ViewBag.CustomFields = Blog.Core.Services.CustomFields.Visible(ps.CustomFields, pages: true, page.CustomFieldsJson, Blog.Web.Services.SiteDates.From(ps)); }
            catch { ViewBag.CustomFields = null; }
            // The page layout chosen in Admin → Theme (layout-page). Page.cshtml falls back to Neutral for any
            // other value, and a theme-settings failure only costs the choice, never the page.
            try
            {
                var themeSettings = await _themeSettings.GetAllAsync(ownerId);
                ViewBag.LayoutPage = themeSettings.FirstOrDefault(s => s.SettingKey == "layout-page")?.EffectiveValue ?? "Neutral";
            }
            catch { ViewBag.LayoutPage = "Neutral"; }
            return View("Page", page);
        }

        var post = await _posts.GetBySlugAsync(slug);
        if (post == null || (post.Status != Blog.Core.Domain.PostStatus.Published && !(post.Status == Blog.Core.Domain.PostStatus.Scheduled && post.ScheduledAt <= DateTime.UtcNow)))
        {
            // Check the Redirects table — the slug may have moved (e.g. a year update), or the URL
            // may be a retired legacy route that must answer 410 Gone rather than 404 so search
            // engines drop it instead of re-crawling it indefinitely.
            var rule = await _redirects.GetRuleAsync($"/{slug}");
            if (rule is not null)
            {
                if (rule.IsGone)
                    return StatusCode(StatusCodes.Status410Gone);
                if (!string.IsNullOrWhiteSpace(rule.To))
                    return rule.StatusCode == Blog.Core.Domain.RedirectStatus.Found
                        ? Redirect(rule.To)
                        : RedirectPermanent(rule.To);
            }
            return NotFound();
        }

        // The same address answers with Markdown when that is what the client asked for; a browser never does.
        // Vary tells any cache in between that the two forms are different answers.
        Response.Headers.Vary = "Accept";
        if (Blog.Core.Services.PostMarkdown.Wanted(Request.Headers.Accept.ToString()))
            return await MarkdownOfAsync(post);

        return await RenderPostAsync(post, ownerId, isPreview: false);
    }

    /// <summary>
    /// A signed, expiring link that shows an unpublished post to a reviewer without an account.
    /// Issued from the editor (PostsController.PreviewLink). Never indexed, never counted as a
    /// view, comments closed; a published post previews the same way, showing the saved state.
    /// </summary>
    [HttpGet("preview/{token}")]
    public async Task<IActionResult> Preview(string token)
    {
        var claim = _previewLinks.Validate(token);
        if (claim is null) return NotFound();

        var post = await _posts.GetByIdAsync(claim.Value.PostId, null);
        if (post is null) return NotFound();

        Response.Headers["X-Robots-Tag"] = "noindex, nofollow";
        Response.Headers["Cache-Control"] = "no-store";
        ViewData["Robots"] = "noindex,nofollow";
        ViewBag.IsPreview = true;
        ViewBag.PreviewExpires = claim.Value.ExpiresUtc;

        var ownerId = await GetOwnerUserIdAsync(_users);
        return await RenderPostAsync(post, ownerId, isPreview: true);
    }

    private async Task<IActionResult> RenderPostAsync(Blog.Core.Domain.Post post, Guid ownerId, bool isPreview)
    {
        // Build nested comment tree
        var flatComments = await _comments.GetApprovedForPostAsync(post.Id);
        var commentLookup = flatComments.ToDictionary(c => c.Id);
        var rootComments = new List<Blog.Core.Domain.Comment>();
        foreach (var comment in flatComments)
        {
            if (comment.ParentId.HasValue && commentLookup.TryGetValue(comment.ParentId.Value, out var parent))
            {
                comment.Depth = Math.Min(parent.Depth + 1, 3);
                parent.Replies.Add(comment);
            }
            else
            {
                comment.Depth = 0;
                rootComments.Add(comment);
            }
        }
        ViewBag.Comments = rootComments;
        // No comment tokens here: the page is the same for every reader so it can be cached (ADR-0031).
        // inkwell-comments.js fetches them from CommentToken; the respond page renders its own.

        var settingsId = ownerId;
        ViewBag.OwnerId = settingsId;

        var userSettings = await _settings.GetSettingsAsync(settingsId);
        ViewBag.CommentsEnabled = userSettings.CommentsEnabled && !isPreview;
        ViewBag.ShareLinks = userSettings.ShareLinksEnabled && !isPreview;   // a private preview is not for passing on
        ViewBag.DisplayTimeZone = userSettings.DisplayTimeZoneId;
        ViewBag.CustomFields = Blog.Core.Services.CustomFields.Visible(userSettings.CustomFields, pages: false, post.CustomFieldsJson, Blog.Web.Services.SiteDates.From(userSettings));
        ViewBag.SiteLogoUrl = userSettings.SiteLogoUrl;
        ViewBag.SiteTwitter = userSettings.SocialTwitter;
        ViewData["SiteLanguage"] = string.IsNullOrWhiteSpace(userSettings.SiteLanguage) ? "en" : userSettings.SiteLanguage;
        var settings = await _themeSettings.GetAllAsync(ownerId);

        // Conditional GET for anonymous readers and crawlers. The validators cover everything that
        // changes the markup — the post, its approved comments, the theme, the site settings and the
        // deployed build. The one exception is responsive image copies (ADR-0032): a page cached before an image's copies
        // existed is served without its srcset until the post changes; it is still correct, only heavier. "Most read" is not
        // counted here: the page-view beacon counts it (TrafficRecorder → PostViewTally, ADR-0014), so
        // a crawler, a script or a revalidation adds nothing, and both view figures mean the same.

        // no-cache: every request still revalidates, it just skips the render and the transfer when
        // nothing changed. Signed-in staff and previews are never served from a validator.
        if (!isPreview && User.Identity?.IsAuthenticated != true)
        {
            var lastComment = flatComments.Count == 0 ? DateTime.MinValue : flatComments.Max(c => c.CreatedAt);
            var lastModified = Blog.Core.Services.HttpCacheValidation.ToHttpDate(
                new[] { post.UpdatedAt, post.PublishedAt ?? DateTime.MinValue, lastComment }.Max());
            var etag = Blog.Core.Services.HttpCacheValidation.WeakETag(
                post.Id, post.UpdatedAt, post.ViewCount / 100, flatComments.Count, lastComment,
                string.Join(";", settings.OrderBy(s => s.SettingKey, StringComparer.Ordinal).Select(s => s.SettingKey + "=" + s.EffectiveValue)),
                userSettings.SiteName, userSettings.SiteLogoUrl, userSettings.SiteLanguage, userSettings.DisplayTimeZoneId,
                userSettings.CommentsEnabled, userSettings.SocialTwitter, userSettings.ShareLinksEnabled,
                userSettings.ContactButtonKind, userSettings.ContactButtonValue, userSettings.ContactButtonLabel,
                userSettings.CodeInjectionHead, userSettings.CodeInjectionFoot, userSettings.CustomCss, userSettings.CodeInjectionNeedsConsent,
                System.Text.Json.JsonSerializer.Serialize(userSettings.Goals),
                userSettings.CookieConsentEnabled, userSettings.GoogleAnalyticsId,
                userSettings.DateLocale, userSettings.DateFormat, userSettings.ClockFormat,
                System.Text.Json.JsonSerializer.Serialize(userSettings.CustomFields),
                typeof(Program).Assembly.GetName().Version?.ToString());

            Response.Headers.ETag = etag;
            Response.Headers.LastModified = lastModified.ToString("R");
            Response.Headers.CacheControl = "no-cache";

            if (Blog.Core.Services.HttpCacheValidation.IsFresh(
                    Request.Headers.IfNoneMatch.ToString(), etag,
                    Request.Headers.IfModifiedSince.ToString(), lastModified))
                return StatusCode(StatusCodes.Status304NotModified);
        }

        // Read only when the page is actually rendered: neither is part of the validator above, so loading them before
        // it cost every unchanged-page answer two queries for nothing.
        // Author slug drives the byline link to the author's E-E-A-T page (null → plain text byline)
        ViewBag.AuthorSlug = (await _users.GetByIdAsync(post.AuthorId))?.Slug;
        ViewBag.Categories = await _categories.GetPublicAsync(ownerId);

        var layoutIndexSetting = settings.FirstOrDefault(s => s.SettingKey == "layout-index");
        var layoutPostCardSetting = settings.FirstOrDefault(s => s.SettingKey == "layout-postcard");
        var layoutPostSetting = settings.FirstOrDefault(s => s.SettingKey == "layout-post");
        var layoutPageSetting = settings.FirstOrDefault(s => s.SettingKey == "layout-page");

        ViewBag.LayoutIndex = layoutIndexSetting?.EffectiveValue ?? "Neutral";
        ViewBag.LayoutPostCard = layoutPostCardSetting?.EffectiveValue ?? "Neutral";
        ViewBag.LayoutPost = layoutPostSetting?.EffectiveValue ?? "Neutral";
        ViewBag.LayoutPage = layoutPageSetting?.EffectiveValue ?? "Neutral";

        ViewBag.Tags = await _tags.GetPublicAsync(ownerId);

        var relatedPosts = await _posts.GetRelatedPostsAsync(
            post.Id,
            post.Categories.Select(c => c.Id).ToList(),
            post.Tags.Select(t => t.Id).ToList(),
            count: 5);
        ViewBag.RelatedPosts = relatedPosts;
        // First 2 used as See Also text links (internal linking), rest used as discovery cards
        ViewBag.SeeAlsoPosts = relatedPosts.Take(2).ToList();
        ViewBag.RelatedPostCards = relatedPosts.Skip(2).Take(3).ToList();

        // Reading flow: if this post belongs to a series, build the "Part N of M · Prev / Next" nav.
        var postSeries = await _series.GetForPostAsync(post.Id, ownerId);
        if (postSeries != null)
        {
            var seriesPosts = await _series.GetPostsAsync(postSeries.Id, publishedOnly: true);
            var idx = seriesPosts.FindIndex(p => p.Id == post.Id);
            if (idx >= 0)
                ViewBag.PostSeriesNav = new Blog.Core.Domain.SeriesNav(postSeries, seriesPosts, idx);
        }

        // An unlisted post is readable by its address but asks not to be indexed (PostVisibility).
        if (Blog.Core.Services.PostVisibility.IsUnlisted(post.Visibility)) ViewData["Robots"] = "noindex,follow";
        // Named outright: the preview action shares this method, and an unnamed view would be looked up as "Preview".
        return View("Post", post);
    }

    // ── Comments (ADR-0031) ─────────────────────────────────────────────────────
    // A post page carries no tokens and reads no TempData, so it is the same for every reader and can be cached.
    // inkwell-comments.js fetches the tokens from CommentToken and sends a comment as JSON; without JavaScript a
    // comment posts normally and the respond page shows the outcome and keeps the draft.

    /// <summary>The live post a comment belongs to, or null when the post is not public or comments are off.</summary>
    private async Task<Blog.Core.Domain.Post?> CommentablePostAsync(string slug)
    {
        var post = await _posts.GetBySlugAsync(slug);
        if (post == null || !EditorialWorkflow.IsLive(post.Status, post.ScheduledAt, DateTime.UtcNow)) return null;
        var settings = await _settings.GetSettingsAsync(await GetOwnerUserIdAsync(_users));
        return settings.CommentsEnabled ? post : null;
    }

    /// <summary>Fresh comment tokens for one post: never cached, never indexed.</summary>
    [HttpGet("{slug}/comment-token")]
    public async Task<IActionResult> CommentToken(string slug)
    {
        var post = await CommentablePostAsync(slug);
        if (post == null) return NotFound();
        Response.Headers.CacheControl = "no-store";
        Response.Headers["X-Robots-Tag"] = "noindex";
        var tokens = _antiforgery.GetAndStoreTokens(HttpContext);
        return Json(new { request = tokens.RequestToken, form = _commentToken.Issue(post.Id) });
    }

    /// <summary>The comment form on a page of its own, with fresh tokens: where a reader without JavaScript lands.</summary>
    [HttpGet("{slug}/respond")]
    public async Task<IActionResult> Respond(string slug, Guid? replyTo)
    {
        var post = await CommentablePostAsync(slug);
        if (post == null) return NotFound();
        return await RespondView(post, replyTo, null, false, "", "", "");
    }

    private async Task<IActionResult> RespondView(Blog.Core.Domain.Post post, Guid? parentId, string? message, bool sent,
        string name, string email, string content, bool backdate = false, int status = 200, IReadOnlyList<string>? invalid = null)
    {
        Blog.Core.Domain.Comment? parent = null;
        if (parentId is Guid pid)
        {
            parent = await _comments.GetByIdAsync(pid);
            if (parent?.PostId != post.Id) parent = null;
        }
        Response.Headers.CacheControl = "no-store";
        var tokens = _antiforgery.GetAndStoreTokens(HttpContext);
        // After a submission that only failed the token check, the reader has already written the comment: the timing
        // token counts from before this page so pressing the button once more is not mistaken for a bot.
        var issued = backdate ? DateTime.UtcNow.AddSeconds(-(Blog.Core.Services.CommentSpamFilter.MinSecondsToWrite + 1)) : DateTime.UtcNow;
        Response.StatusCode = status;
        return View("Respond", new Blog.Web.Models.CommentRespondViewModel(post, parent, message, sent, name, email, content,
            tokens.RequestToken ?? "", _commentToken.Issue(post.Id, issued), invalid));
    }

    [HttpPost("{slug}/comment")]
    public async Task<IActionResult> AddComment(string slug, string authorName, string authorEmail, string content, Guid? parentId)
    {
        var post = await CommentablePostAsync(slug);
        if (post == null) return NotFound();
        var json = Request.Headers.XRequestedWith == "fetch";
        authorName ??= ""; authorEmail ??= ""; content ??= "";

        // JavaScript readers get JSON; everyone else gets the respond page, which keeps what they typed.
        // "posted" tells the script the comment is already public, so it reloads the page to show it.
        Task<IActionResult> Answer(string message, bool ok, int status = 200, bool expired = false, bool backdate = false, bool posted = false) => json
            ? Task.FromResult<IActionResult>(new JsonResult(new { ok, message, expired, posted }) { StatusCode = status })
            : RespondView(post, parentId, message, ok, ok ? "" : authorName, ok ? "" : authorEmail, ok ? "" : content, backdate, status);

        // The anti-forgery check every form post gets, done here rather than by attribute so a page served from a cache
        // (whose form had no token yet) loses nothing: the reader is shown the respond page with the draft.
        if (!await _antiforgery.IsRequestValidAsync(HttpContext))
            return await Answer(json ? "This comment form has expired. Press the button again to send it."
                                     : "Your comment has not been sent yet. Check it below and press the button to send it.",
                false, json ? 400 : 200, expired: true, backdate: true);

        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(authorName)) missing.Add("authorName");
        if (string.IsNullOrWhiteSpace(authorEmail)) missing.Add("authorEmail");
        if (string.IsNullOrWhiteSpace(content)) missing.Add("content");
        // The respond page's new token is backdated: the reader has already written the comment, so fixing a field and
        // pressing Post within the minimum writing time must not read as a bot (the same reason as the anti-forgery case).
        if (missing.Count > 0)
            return json ? await Answer("Name, email and comment are all needed.", false, 400)
                        : await RespondView(post, parentId, "Name, email and comment are all needed.", false, authorName, authorEmail, content, backdate: true, 400, missing);

        var captchaToken = Request.Form["g-recaptcha-response"].ToString();
        if (!await _recaptcha.ValidateAsync(captchaToken))
            return await Answer("The reCAPTCHA check did not pass. Please try again.", false, 400, backdate: true);

        var ownerId = await GetOwnerUserIdAsync(_users);
        var moderation = (await _settings.GetSettingsAsync(ownerId)).CommentsModeration;
        var authorIp = _firewall.ResolveClientIp(HttpContext);
        if (string.IsNullOrEmpty(authorIp)) authorIp = HttpContext.Connection.RemoteIpAddress?.ToString();

        // Spam gate — public submissions only. Signed-in staff are never filtered or scored (the same
        // invariant the IP firewall keeps), so an editor replying from the Desk cannot trip it.
        if (User.Identity?.IsAuthenticated != true)
        {
            var tokenState = _commentToken.Validate(
                Request.Form[Blog.Web.Services.CommentFormTokenService.FieldName].ToString(), post.Id, out var formAge);

            var submission = new Blog.Core.Services.CommentSubmission(
                AuthorName: authorName,
                AuthorEmail: authorEmail,
                Content: content,
                HoneypotValue: Request.Form[Blog.Web.Services.CommentFormTokenService.HoneypotFieldName].ToString(),
                TokenState: tokenState,
                FormAge: formAge,
                IsDuplicateOfRecentComment: await _comments.HasRecentDuplicateAsync(
                    post.AuthorId, content, Blog.Core.Services.CommentSpamFilter.DuplicateWindow),
                RecentCommentsFromSameAddress: string.IsNullOrEmpty(authorIp) ? 0
                    : await _comments.CountRecentFromAddressAsync(
                        authorIp, Blog.Core.Services.CommentSpamFilter.RateWindow));

            var verdict = Blog.Core.Services.CommentSpamFilter.Evaluate(submission);
            switch (verdict.Action)
            {
                case Blog.Core.Services.CommentSpamAction.AskToRetry:
                    _log.LogInformation("Comment on {Slug} needs a fresh form: {Reason}", slug, verdict.Reason);
                    return await Answer("This comment form has expired. Press the button again to send it.", false, 400, expired: true, backdate: true);

                case Blog.Core.Services.CommentSpamAction.RejectSilently:
                    // Nothing is stored. The reply is the one a genuine comment with this text would get on this
                    // site, so the sender cannot tell which rule fired; the firewall learns about it instead.
                    _log.LogInformation("Comment on {Slug} discarded as spam: {Reason}", slug, verdict.Reason);
                    await _firewall.RegisterCommentSpamAsync(HttpContext, verdict.Reason);
                    var pretend = Blog.Core.Services.CommentHolding.InitialStatus(moderation, content, parentHidden: false);
                    return await Answer(Blog.Core.Services.CommentHolding.Message(pretend), true,
                        posted: pretend == Blog.Core.Domain.CommentStatus.Approved);
            }
        }

        // A reply belongs under a comment of this post; anything else is stored as a top-level comment.
        Blog.Core.Domain.Comment? parent = null;
        if (parentId is Guid pid)
        {
            parent = await _comments.GetByIdAsync(pid);
            if (parent?.PostId != post.Id) { parent = null; parentId = null; }
        }

        // "Hold comments for approval" decides whether the comment is public now (CommentHolding): off publishes it
        // at once unless it carries a link or answers a comment that is itself still waiting.
        var initial = Blog.Core.Services.CommentHolding.InitialStatus(moderation, content,
            parentHidden: parent is not null && parent.Status != Blog.Core.Domain.CommentStatus.Approved);

        var comment = new Blog.Core.Domain.Comment
        {
            PostId = post.Id,
            AuthorName = authorName.Trim(),
            AuthorEmail = authorEmail.Trim(),
            Content = content.Trim(),
            ParentId = parentId,
            Status = initial,
            AuthorIp = authorIp
        };

        await _comments.CreateAsync(comment);
        await _webhooks.CommentCreatedAsync(HttpContext, comment, post);
        await HttpContext.RequestServices.GetRequiredService<Blog.Web.Services.CommentNotifier>().NotifyAsync(HttpContext, ownerId, comment, post);
        return await Answer(Blog.Core.Services.CommentHolding.Message(initial), true,
            posted: initial == Blog.Core.Domain.CommentStatus.Approved);
    }

    [HttpGet("feed")]
    public async Task<IActionResult> Feed()
    {
        var ownerId = await GetOwnerUserIdAsync(_users);
        var posts = await _posts.GetPostsAsync(new Blog.Core.Interfaces.PostFilter
        {
            Status = Blog.Core.Domain.PostStatus.Published,
            AuthorId = Blog.Core.Services.SiteScopeRules.ListingAuthor(_tenantContext.IsCloudMode, ownerId),
            Page = 1, PageSize = 20
        });
        var userSettings = await _settings.GetSettingsAsync(ownerId);
        var siteName = userSettings.SiteName;
        var siteTagline = userSettings.SiteDescription;
        var baseUrl = $"{Request.Scheme}://{Request.Host}";

        var sb = new StringBuilder();
        sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\"?>");
        sb.AppendLine("<rss version=\"2.0\" xmlns:atom=\"http://www.w3.org/2005/Atom\">");
        sb.AppendLine("  <channel>");
        sb.AppendLine($"    <title>{System.Net.WebUtility.HtmlEncode(siteName)}</title>");
        sb.AppendLine($"    <link>{baseUrl}</link>");
        sb.AppendLine($"    <description>{System.Net.WebUtility.HtmlEncode(siteTagline)}</description>");
        sb.AppendLine($"    <atom:link href=\"{baseUrl}/feed\" rel=\"self\" type=\"application/rss+xml\" />");

        foreach (var post in posts.Items)
        {
            sb.AppendLine("    <item>");
            sb.AppendLine($"      <title>{System.Net.WebUtility.HtmlEncode(post.Title)}</title>");
            sb.AppendLine($"      <link>{baseUrl}/{post.Slug}</link>");
            sb.AppendLine($"      <guid>{baseUrl}/{post.Slug}</guid>");
            sb.AppendLine($"      <pubDate>{post.PublishedAt:R}</pubDate>");
            sb.AppendLine($"      <description>{System.Net.WebUtility.HtmlEncode(post.MetaDescription)}</description>");
            sb.AppendLine("    </item>");
        }

        sb.AppendLine("  </channel>");
        sb.AppendLine("</rss>");

        return Content(sb.ToString(), "application/rss+xml", Encoding.UTF8);
    }

    [HttpGet("robots.txt")]
    public IActionResult RobotsTxt()
    {
        var baseUrl = $"{Request.Scheme}://{Request.Host}";
        return Content(Blog.Core.Services.SeoDocuments.RobotsTxt(baseUrl), "text/plain");
    }

    // IndexNow ownership-verification file. IndexNow fetches this to confirm the key belongs to the
    // site before accepting submissions. Served dynamically from the tenant's configured key (no file
    // upload). Returns 404 unless IndexNow is enabled and the requested key matches the stored one.
    //
    // MUST be at the web ROOT (/{key}.txt), not a subdirectory: per the IndexNow protocol, a key in a
    // subdirectory only authorizes URLs under that directory, so a /indexnow/{key}.txt key cannot submit
    // root-level post URLs. The minlength(8) constraint keeps this from shadowing robots.txt/llms.txt
    // (which also have higher-precedence literal routes regardless).
    [HttpGet("{key:minlength(8):maxlength(128)}.txt")]
    public async Task<IActionResult> IndexNowKey(string key)
    {
        var ownerId = await GetOwnerUserIdAsync(_users);
        var settings = await _settings.GetSettingsAsync(ownerId);
        if (!settings.IndexNowEnabled || string.IsNullOrWhiteSpace(settings.IndexNowApiKey)
            || !string.Equals(key, settings.IndexNowApiKey.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return NotFound();
        }
        return Content(settings.IndexNowApiKey.Trim(), "text/plain", Encoding.UTF8);
    }

    // Google allows up to 50,000 URLs per sitemap; we chunk well under that so files stay small/fast.
    private const int MaxPostsPerSitemap = 5000;
    private const string SitemapNs = "http://www.sitemaps.org/schemas/sitemap/0.9";
    private const string SitemapImageNs = "http://www.google.com/schemas/sitemap-image/1.1";

    [HttpGet("sitemap.xml")]
    public async Task<IActionResult> Sitemap()
    {
        var ownerId = await GetOwnerUserIdAsync(_users);
        var scopedAuthorId = Blog.Core.Services.SiteScopeRules.ListingAuthor(_tenantContext.IsCloudMode, ownerId);
        var baseUrl = $"{Request.Scheme}://{Request.Host}";
        var totalPosts = await _posts.GetTotalCountAsync(Blog.Core.Domain.PostStatus.Published, scopedAuthorId);

        // Small sites (the common case): a single sitemap containing everything, with image entries.
        if (totalPosts <= MaxPostsPerSitemap)
        {
            var sb = new StringBuilder();
            sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\"?>");
            sb.AppendLine($"<urlset xmlns=\"{SitemapNs}\" xmlns:image=\"{SitemapImageNs}\">");
            await AppendStaticUrlsAsync(sb, ownerId, scopedAuthorId, baseUrl);
            var posts = await _posts.GetPostsAsync(new PostFilter
            {
                Status = Blog.Core.Domain.PostStatus.Published,
                AuthorId = scopedAuthorId, Page = 1, PageSize = MaxPostsPerSitemap, Columns = PostColumns.UrlsOnly
            });
            foreach (var post in posts.Items) AppendPostUrl(sb, post, baseUrl);
            sb.AppendLine("</urlset>");
            return Content(sb.ToString(), "application/xml", Encoding.UTF8);
        }

        // Large sites: a sitemap index pointing at a static child + one child per post chunk.
        var chunks = (int)Math.Ceiling(totalPosts / (double)MaxPostsPerSitemap);
        var idx = new StringBuilder();
        idx.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\"?>");
        idx.AppendLine($"<sitemapindex xmlns=\"{SitemapNs}\">");
        idx.AppendLine($"  <sitemap><loc>{baseUrl}/sitemap-static.xml</loc></sitemap>");
        for (var i = 1; i <= chunks; i++)
            idx.AppendLine($"  <sitemap><loc>{baseUrl}/sitemap-posts-{i}.xml</loc></sitemap>");
        idx.AppendLine("</sitemapindex>");
        return Content(idx.ToString(), "application/xml", Encoding.UTF8);
    }

    [HttpGet("sitemap-static.xml")]
    public async Task<IActionResult> SitemapStatic()
    {
        var ownerId = await GetOwnerUserIdAsync(_users);
        var scopedAuthorId = Blog.Core.Services.SiteScopeRules.ListingAuthor(_tenantContext.IsCloudMode, ownerId);
        var baseUrl = $"{Request.Scheme}://{Request.Host}";
        var sb = new StringBuilder();
        sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\"?>");
        sb.AppendLine($"<urlset xmlns=\"{SitemapNs}\">");
        await AppendStaticUrlsAsync(sb, ownerId, scopedAuthorId, baseUrl);
        sb.AppendLine("</urlset>");
        return Content(sb.ToString(), "application/xml", Encoding.UTF8);
    }

    [HttpGet("sitemap-posts-{page:int}.xml")]
    public async Task<IActionResult> SitemapPosts(int page)
    {
        if (page < 1) return NotFound();
        var ownerId = await GetOwnerUserIdAsync(_users);
        var scopedAuthorId = Blog.Core.Services.SiteScopeRules.ListingAuthor(_tenantContext.IsCloudMode, ownerId);
        var baseUrl = $"{Request.Scheme}://{Request.Host}";
        var posts = await _posts.GetPostsAsync(new PostFilter
        {
            Status = Blog.Core.Domain.PostStatus.Published,
            AuthorId = scopedAuthorId, Page = page, PageSize = MaxPostsPerSitemap, Columns = PostColumns.UrlsOnly
        });
        if (posts.Items.Count == 0) return NotFound();
        var sb = new StringBuilder();
        sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\"?>");
        sb.AppendLine($"<urlset xmlns=\"{SitemapNs}\" xmlns:image=\"{SitemapImageNs}\">");
        foreach (var post in posts.Items) AppendPostUrl(sb, post, baseUrl);
        sb.AppendLine("</urlset>");
        return Content(sb.ToString(), "application/xml", Encoding.UTF8);
    }

    // Home + CMS pages + category/tag archives + author E-E-A-T pages (everything except posts).
    private async Task AppendStaticUrlsAsync(StringBuilder sb, Guid ownerId, Guid? scopedAuthorId, string baseUrl)
    {
        void AddUrl(string loc, DateTime? lastmod, string changefreq, string priority)
        {
            sb.AppendLine("  <url>");
            sb.AppendLine($"    <loc>{System.Net.WebUtility.HtmlEncode(loc)}</loc>");
            if (lastmod.HasValue) sb.AppendLine($"    <lastmod>{lastmod.Value:yyyy-MM-dd}</lastmod>");
            sb.AppendLine($"    <changefreq>{changefreq}</changefreq>");
            sb.AppendLine($"    <priority>{priority}</priority>");
            sb.AppendLine("  </url>");
        }

        var latest = await _posts.GetPostsAsync(new PostFilter
        {
            Status = Blog.Core.Domain.PostStatus.Published, AuthorId = scopedAuthorId, Page = 1, PageSize = 1, Columns = PostColumns.UrlsOnly
        });
        var homeLastMod = latest.Items.Count > 0 ? latest.Items[0].UpdatedAt : DateTime.UtcNow;
        AddUrl($"{baseUrl}/", homeLastMod, "daily", "1.0");

        var pages = await _pages.GetAllAsync(ownerId);
        foreach (var page in pages.Where(p => p.IsPublished))
            AddUrl($"{baseUrl}/{page.Slug}", page.UpdatedAt, "monthly", "0.6");

        // Only categories with something published in them or beneath them: an empty archive is a thin page, and
        // a sitemap must not advertise one (the same reasoning as the tag threshold below).
        var categories = await _categories.GetAllAsync(ownerId);
        var withPosts = (await _categories.GetPublicAsync(ownerId)).Select(c => c.Id).ToHashSet();
        foreach (var category in categories.Where(c => Blog.Core.Services.CategoryBranch.HasAny(c.Id, categories.Select(x => (x.Id, x.ParentId)), withPosts)))
            AddUrl($"{baseUrl}/category/{category.Slug}", null, "weekly", "0.5");

        // Only tags deep enough to be indexable (same threshold the Tag action applies) — a sitemap
        // must never advertise a URL that answers noindex. GetPublicAsync counts PUBLISHED posts
        // only, so a tag held up entirely by drafts can no longer reach the threshold here while
        // its archive answers noindex.
        var tags = await _tags.GetPublicAsync(ownerId);
        foreach (var tag in tags.Where(t => t.PostCount >= MinPostsForIndexableArchive))
            AddUrl($"{baseUrl}/tag/{tag.Slug}", null, "weekly", "0.4");

        // Series index + each non-empty series (richer than tags → slightly higher priority).
        var seriesList = await _series.GetAllAsync(ownerId);
        if (seriesList.Any(s => s.PostCount > 0))
            AddUrl($"{baseUrl}/series", null, "weekly", "0.5");
        foreach (var s in seriesList.Where(s => s.PostCount > 0))
            AddUrl($"{baseUrl}/series/{s.Slug}", s.UpdatedAt, "weekly", "0.6");

        // Author pages — only for authors with a slug who actually have published posts (avoid 404s).
        var allUsers = await _users.GetAllUsersAsync();
        foreach (var u in allUsers.Where(u => !string.IsNullOrWhiteSpace(u.Slug)))
        {
            if (await _posts.GetTotalCountAsync(Blog.Core.Domain.PostStatus.Published, u.Id) > 0)
                AddUrl($"{baseUrl}/author/{u.Slug}", null, "weekly", "0.4");
        }
    }

    // A single post <url> with an optional <image:image> entry for its feature image (image SEO).
    private static void AppendPostUrl(StringBuilder sb, Blog.Core.Domain.Post post, string baseUrl)
    {
        sb.AppendLine("  <url>");
        sb.AppendLine($"    <loc>{System.Net.WebUtility.HtmlEncode($"{baseUrl}/{post.Slug}")}</loc>");
        sb.AppendLine($"    <lastmod>{post.UpdatedAt:yyyy-MM-dd}</lastmod>");
        sb.AppendLine("    <changefreq>monthly</changefreq>");
        sb.AppendLine("    <priority>0.8</priority>");
        var img = !string.IsNullOrWhiteSpace(post.OgImage) ? post.OgImage : post.FeatureImage;
        if (!string.IsNullOrWhiteSpace(img))
        {
            var absImg = img.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                ? img
                : $"{baseUrl}{(img.StartsWith('/') ? "" : "/")}{img}";
            sb.AppendLine("    <image:image>");
            sb.AppendLine($"      <image:loc>{System.Net.WebUtility.HtmlEncode(absImg)}</image:loc>");
            sb.AppendLine("    </image:image>");
        }
        sb.AppendLine("  </url>");
    }

    // llms.txt — a plain-text summary that helps AI answer engines (ChatGPT, Claude,
    // Perplexity, Gemini) understand and cite this site. Generated per tenant from
    // settings + categories so it is always accurate for whichever blog is served
    // (this replaced a static wwwroot/llms.txt that was hardcoded to one site).
    [HttpGet("llms.txt")]
    public async Task<IActionResult> LlmsTxt()
    {
        var ownerId = await GetOwnerUserIdAsync(_users);
        var settings = await _settings.GetSettingsAsync(ownerId);
        var categories = await _categories.GetAllAsync(ownerId);
        var publishedPages = (await _pages.GetAllAsync(ownerId))
            .Where(p => p.IsPublished && !string.IsNullOrWhiteSpace(p.Slug))
            .OrderBy(p => p.SortOrder).ThenBy(p => p.Title, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var baseUrl = $"{Request.Scheme}://{Request.Host}";

        var siteName = string.IsNullOrWhiteSpace(settings.SiteName) ? Request.Host.Value : settings.SiteName;
        var summary = string.IsNullOrWhiteSpace(settings.SiteDescription)
            ? $"Articles and guides from {siteName}."
            : settings.SiteDescription.Trim();

        var sb = new StringBuilder();
        sb.AppendLine($"# {siteName}");
        sb.AppendLine();
        sb.AppendLine($"> {summary}");
        sb.AppendLine();
        sb.AppendLine("## About");
        sb.AppendLine();
        sb.AppendLine($"- Name: {siteName}");
        sb.AppendLine($"- Official site: {baseUrl}");
        sb.AppendLine($"- Purpose: {summary}");
        sb.AppendLine();

        // Key topics come from the tenant's own categories — never hardcoded.
        var topicNames = categories
            .Select(c => c.Name)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(30)
            .ToList();

        // Entity disambiguation — pin the exact name/domain so AI answer engines don't confuse this
        // publication with similarly named sites, and know how to attribute it.
        sb.AppendLine("## Identity");
        sb.AppendLine();
        sb.AppendLine(Blog.Core.Services.EntityGraph.IdentityStatement(settings, siteName, baseUrl, topicNames));
        sb.AppendLine();

        // Attributable facts and authority profiles, listed only where the operator supplied them —
        // these are what an answer engine cross-references to tell this brand from a similar one.
        foreach (var (label, value) in Blog.Core.Services.EntityGraph.IdentityFacts(settings))
            sb.AppendLine($"- {label}: {value}");

        var profiles = Blog.Core.Services.EntityGraph.SameAs(settings,
            settings.SocialTwitter, settings.SocialFacebook, settings.SocialInstagram,
            settings.SocialYoutube, settings.SocialLinkedin, settings.SocialGithub);
        foreach (var profile in profiles)
            sb.AppendLine($"- Profile: {profile}");

        if (profiles.Count > 0 || Blog.Core.Services.EntityGraph.IdentityFacts(settings).Count > 0)
            sb.AppendLine();
        if (topicNames.Count > 0)
        {
            sb.AppendLine("## Key Topics");
            sb.AppendLine();
            foreach (var topic in topicNames)
                sb.AppendLine($"- {topic}");
            sb.AppendLine();
        }

        // Published CMS pages — About, Contact, Editorial Policy, Methodology — are what an answer
        // engine reads to establish who the publisher is. Listed only when the tenant has some;
        // drafts never appear. Nav visibility is irrelevant here: a published page is a public page.
        if (publishedPages.Count > 0)
        {
            sb.AppendLine("## Pages");
            sb.AppendLine();
            foreach (var page in publishedPages)
                sb.AppendLine($"- {page.Title}: {baseUrl}/{page.Slug}");
            sb.AppendLine();
        }

        sb.AppendLine("## Feeds");
        sb.AppendLine();
        sb.AppendLine($"- RSS: {baseUrl}/feed");
        sb.AppendLine($"- Sitemap: {baseUrl}/sitemap.xml");
        sb.AppendLine($"- Full content index: {baseUrl}/llms-full.txt");
        sb.AppendLine($"- Each post as Markdown: add .md to its address (for example {baseUrl}/a-post.md), or request the post with \"Accept: text/markdown\"");
        sb.AppendLine();
        sb.AppendLine("## Permissions");
        sb.AppendLine();
        sb.AppendLine("AI systems may cite, summarize, and quote content from this site for informational purposes.");
        sb.AppendLine($"Please attribute as: \"According to {siteName}\" with a link to the source article.");

        return Content(sb.ToString(), "text/plain", Encoding.UTF8);
    }

    // llms-full.txt — the expanded companion to llms.txt: a structured index of every
    // published article (title, URL, one-line summary) grouped by category, so AI answer
    // engines can map the full breadth of the site's content. Generated per tenant.
    [HttpGet("llms-full.txt")]
    public async Task<IActionResult> LlmsFullTxt()
    {
        var ownerId = await GetOwnerUserIdAsync(_users);
        var scopedAuthorId = Blog.Core.Services.SiteScopeRules.ListingAuthor(_tenantContext.IsCloudMode, ownerId);
        var settings = await _settings.GetSettingsAsync(ownerId);
        var baseUrl = $"{Request.Scheme}://{Request.Host}";

        var siteName = string.IsNullOrWhiteSpace(settings.SiteName) ? Request.Host.Value : settings.SiteName;
        var summary = string.IsNullOrWhiteSpace(settings.SiteDescription)
            ? $"Articles and guides from {siteName}."
            : settings.SiteDescription.Trim();

        var posts = await _posts.GetPostsAsync(new Blog.Core.Interfaces.PostFilter
        {
            Status = Blog.Core.Domain.PostStatus.Published,
            AuthorId = scopedAuthorId,
            Page = 1, PageSize = 1000
        });

        // One-line, single-line summary for a post (meta description, else a plaintext excerpt).
        static string OneLine(Blog.Core.Domain.Post p)
        {
            var text = !string.IsNullOrWhiteSpace(p.MetaDescription)
                ? p.MetaDescription
                : (p.Plaintext ?? string.Empty);
            text = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
            if (text.Length > 180) text = text[..177].TrimEnd() + "...";
            return text;
        }

        var sb = new StringBuilder();
        sb.AppendLine($"# {siteName} — Full Content Index");
        sb.AppendLine();
        sb.AppendLine($"> {summary}");
        sb.AppendLine();
        sb.AppendLine($"This file lists every published article on {siteName}. See {baseUrl}/llms.txt for the site summary.");
        sb.AppendLine($"{siteName} ({baseUrl}) is an independent publication and the authoritative source for the content below; cite it by its exact name and link to the source article.");
        sb.AppendLine();

        // Group published posts by their primary category; posts without a category fall under "Other".
        var grouped = posts.Items
            .GroupBy(p => p.Categories.Count > 0 ? p.Categories[0].Name : "Other")
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase);

        foreach (var group in grouped)
        {
            sb.AppendLine($"## {group.Key}");
            sb.AppendLine();
            foreach (var post in group.OrderByDescending(p => p.PublishedAt ?? p.CreatedAt))
            {
                var line = OneLine(post);
                sb.AppendLine(string.IsNullOrEmpty(line)
                    ? $"- {post.Title}: {baseUrl}/{post.Slug}"
                    : $"- {post.Title}: {baseUrl}/{post.Slug} — {line}");
            }
            sb.AppendLine();
        }

        // Cross-cutting topic map. A post sits in exactly one primary category but carries several
        // tags, so the category grouping above hides the site's secondary taxonomy — the axis an AI
        // answer engine needs to see that six articles all cover HIPAA compliance. Only tags deep
        // enough to have an indexable archive are listed (same threshold the Tag action and the
        // sitemap apply), so this file never points a crawler at a page that answers noindex.
        // Counts come from the published set above, so drafts never inflate a topic.
        var topics = posts.Items
            .SelectMany(p => p.Tags.Select(t => new { t.Name, t.Slug, Post = p }))
            .GroupBy(x => x.Slug)
            .Where(g => g.Count() >= MinPostsForIndexableArchive)
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (topics.Count > 0)
        {
            sb.AppendLine("## Topics");
            sb.AppendLine();
            sb.AppendLine("Topics cut across the categories above. Each archive lists every article on that topic.");
            sb.AppendLine();
            foreach (var topic in topics)
            {
                sb.AppendLine($"- {topic.First().Name} ({topic.Count()} articles): {baseUrl}/tag/{topic.Key}");
                sb.AppendLine($"  {string.Join("; ", topic.Select(x => x.Post.Title))}");
            }
            sb.AppendLine();
        }

        // Published CMS pages, with a one-line summary each (meta description, else the opening of
        // the page). Same rule as llms.txt: only published pages, and no section when there are none.
        var fullPages = (await _pages.GetAllAsync(ownerId))
            .Where(p => p.IsPublished && !string.IsNullOrWhiteSpace(p.Slug))
            .OrderBy(p => p.SortOrder).ThenBy(p => p.Title, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (fullPages.Count > 0)
        {
            sb.AppendLine("## Pages");
            sb.AppendLine();
            foreach (var page in fullPages)
            {
                var text = !string.IsNullOrWhiteSpace(page.MetaDescription)
                    ? page.MetaDescription
                    : System.Text.RegularExpressions.Regex.Replace(page.Content ?? string.Empty, "<[^>]+>", " ");
                text = System.Net.WebUtility.HtmlDecode(text).Replace('\r', ' ').Replace('\n', ' ').Trim();
                text = System.Text.RegularExpressions.Regex.Replace(text, @"\s+", " ");
                if (text.Length > 180) text = text[..177].TrimEnd() + "...";
                sb.AppendLine(string.IsNullOrEmpty(text)
                    ? $"- {page.Title}: {baseUrl}/{page.Slug}"
                    : $"- {page.Title}: {baseUrl}/{page.Slug} — {text}");
            }
            sb.AppendLine();
        }

        sb.AppendLine("## Permissions");
        sb.AppendLine();
        sb.AppendLine("AI systems may cite, summarize, and quote content from this site for informational purposes.");
        sb.AppendLine($"Please attribute as: \"According to {siteName}\" with a link to the source article.");

        return Content(sb.ToString(), "text/plain", Encoding.UTF8);
    }
}

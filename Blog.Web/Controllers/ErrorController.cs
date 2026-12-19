using Blog.Core.Interfaces;
using Blog.Web.Services;
using Microsoft.AspNetCore.Mvc;

namespace Blog.Web.Controllers;

public class ErrorController : Controller
{
    private readonly ISettingRepository _settings;
    private readonly ITenantContext _tenantContext;
    private readonly ErrorLogService _errorLog;
    private readonly IPostRepository _posts;
    private readonly ICustomThemeSettingRepository _themeSettings;
    private readonly ICategoryRepository _categories;
    private readonly ITagRepository _tags;

    public ErrorController(ISettingRepository settings, ITenantContext tenantContext, ErrorLogService errorLog, IPostRepository posts,
        ICustomThemeSettingRepository themeSettings, ICategoryRepository categories, ITagRepository tags)
    {
        _settings = settings;
        _tenantContext = tenantContext;
        _errorLog = errorLog;
        _posts = posts;
        _themeSettings = themeSettings;
        _categories = categories;
        _tags = tags;
    }

    [Route("error/{statusCode}")]
    public async Task<IActionResult> HttpStatusCodeHandler(int statusCode)
    {
        // Log 4xx here (missing resources etc.). 5xx are logged with full exception detail by the
        // exception-logging middleware, so skip them here to avoid double-counting.
        if (statusCode >= 400 && statusCode < 500)
        {
            var reExec = HttpContext.Features.Get<Microsoft.AspNetCore.Diagnostics.IStatusCodeReExecuteFeature>();
            var originalPath = reExec?.OriginalPath ?? HttpContext.Request.Path.Value ?? "/";
            // Rebuild a context-ish record using the original (pre-reexecute) path.
            HttpContext.Request.Path = originalPath;
            await _errorLog.RecordAsync(HttpContext, statusCode);
        }

        var userId = _tenantContext.IsResolved ? _tenantContext.UserId : Guid.Empty;
        var userSettings = await _settings.GetSettingsAsync(userId);
        ViewBag.SiteName = userSettings.SiteName;
        ViewBag.Tagline = userSettings.SiteDescription;

        switch (statusCode)
        {
            case 404:
                ViewData["Title"] = "Page Not Found";
                // A dead end strands the reader: echo what they asked for (so a typo is obvious),
                // offer search, and show what other readers open most. Fail-open — an empty list
                // just hides the section.
                ViewBag.RequestedPath = HttpContext.Request.Path.Value ?? "/";
                try
                {
                    ViewBag.PopularPosts = await _posts.GetMostReadAsync(5, Blog.Core.Services.SiteScopeRules.ListingAuthor(_tenantContext.IsCloudMode, userId));
                }
                catch { ViewBag.PopularPosts = new List<Blog.Core.Domain.Post>(); }
                await LoadListingSidebarAsync(userId);
                return View("NotFound");
            case 410:
                // Deliberately retired URL (e.g. a legacy product route). Distinct from 404 so the
                // page can explain the removal and point at what replaced it.
                ViewData["Title"] = "Page No Longer Available";
                // The sidebar's Popular Post box is the "somewhere useful" here; the page itself lists nothing.
                try { ViewBag.PopularPosts = await _posts.GetMostReadAsync(4, Blog.Core.Services.SiteScopeRules.ListingAuthor(_tenantContext.IsCloudMode, userId)); }
                catch { ViewBag.PopularPosts = new List<Blog.Core.Domain.Post>(); }
                await LoadListingSidebarAsync(userId);
                return View("Gone");
            default:
                ViewData["Title"] = "An Error Occurred";
                return View("GenericError");
        }
    }

    /// <summary>
    /// The index layout, categories and tags for the listing sidebar. Classic and Neutral show the 404 and 410 pages in
    /// the article column with that sidebar (2026-12-13). Fail open: if anything here throws, LayoutIndex stays null and
    /// the page renders in its plain centred form without a sidebar. An error page must never fail.
    /// </summary>
    private async Task LoadListingSidebarAsync(Guid userId)
    {
        try
        {
            var theme = await _themeSettings.GetAllAsync(userId);
            ViewBag.LayoutIndex = theme.FirstOrDefault(s => s.SettingKey == "layout-index")?.EffectiveValue ?? "Neutral";
            ViewBag.Categories = await _categories.GetPublicAsync(userId);
            ViewBag.Tags = await _tags.GetPublicAsync(userId);
        }
        catch { ViewBag.LayoutIndex = null; }
    }
}


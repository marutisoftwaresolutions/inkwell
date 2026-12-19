using Blog.Core.Interfaces;
using Microsoft.AspNetCore.Mvc;
using Blog.Web.Services.Imaging;

namespace Blog.Web.Controllers;

[Route("og-image")]
public class OgImageController : Controller
{
    private readonly IPostRepository _posts;
    private readonly ISettingRepository _settings;
    private readonly ITenantContext _tenantContext;
    private readonly IUserRepository _users;
    private readonly IWebHostEnvironment _env;

    public OgImageController(IPostRepository posts, ISettingRepository settings,
        ITenantContext tenantContext, IUserRepository users, IWebHostEnvironment env)
    {
        _posts = posts;
        _settings = settings;
        _tenantContext = tenantContext;
        _users = users;
        _env = env;
    }

    [HttpGet("{slug}.png")]
    [ResponseCache(Duration = 86400, Location = ResponseCacheLocation.Any)]
    public async Task<IActionResult> Generate(string slug)
    {
        // Serve cached file if it already exists
        var cachePath = Path.Combine(_env.WebRootPath, "og-cache", $"{slug}.png");
        if (System.IO.File.Exists(cachePath))
            return PhysicalFile(cachePath, "image/png");

        var post = await _posts.GetBySlugAsync(slug);
        // The social card shows the title: only for a post readers can see (not a draft or a post in review).
        if (post == null || !Blog.Core.Services.EditorialWorkflow.IsLive(post.Status, post.ScheduledAt, DateTime.UtcNow)) return NotFound();

        var ownerId = await GetOwnerIdAsync();
        var siteSettings = await _settings.GetSettingsAsync(ownerId);
        var siteName = siteSettings.SiteName ?? "Blog";
        var category = post.Categories.FirstOrDefault()?.Name ?? string.Empty;
        var author = string.IsNullOrEmpty(post.AuthorName) ? string.Empty : $"by {post.AuthorName}";

        // 1200 x 630, drawn with the Geist fonts shipped in Assets/Fonts, so the card looks the same on every host.
        var png = ImageEngine.RenderSocialCard(post.Title, siteName, category, author);

        // Cache to disk for subsequent requests
        Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);
        await System.IO.File.WriteAllBytesAsync(cachePath, png);

        return File(png, "image/png");
    }

    private async Task<Guid> GetOwnerIdAsync()
    {
        if (_tenantContext.IsCloudMode && _tenantContext.IsResolved)
            return _tenantContext.UserId;
        var admin = await _users.GetFirstAdminAsync();
        return admin?.Id ?? Guid.Empty;
    }
}

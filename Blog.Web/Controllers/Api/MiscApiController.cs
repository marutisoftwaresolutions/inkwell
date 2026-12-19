using Blog.Core.Domain;
using Blog.Core.Interfaces;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;

namespace Blog.Web.Controllers.Api;

[ApiController]
[Route("api/v1")]
[Produces("application/json")]
public class MiscApiController : ControllerBase
{
    private readonly ICategoryRepository _categories;
    private readonly ITagRepository _tags;
    private readonly ICommentRepository _comments;
    private readonly IMediaRepository _media;
    private readonly IUserRepository _users;
    private readonly ITenantContext _tenantContext;
    private readonly Blog.Web.Services.AuditService _audit;
    private readonly IPostRepository _posts;
    private const string Bearer = JwtBearerDefaults.AuthenticationScheme;

    public MiscApiController(ICategoryRepository categories, ITagRepository tags,
        ICommentRepository comments, IMediaRepository media, IUserRepository users,
        ITenantContext tenantContext, Blog.Web.Services.AuditService audit, IPostRepository posts)
    {
        _posts = posts;
        _audit = audit;
        _categories = categories;
        _tags = tags;
        _comments = comments;
        _media = media;
        _users = users;
        _tenantContext = tenantContext;
    }

    /// <summary>The API described as an OpenAPI 3.1 document, for client generators and API explorers. Public: it lists routes, never data.</summary>
    [HttpGet("openapi.json")]
    public IActionResult OpenApi()
    {
        var version = System.Reflection.CustomAttributeExtensions.GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(typeof(Program).Assembly)
            ?.InformationalVersion.Split('+')[0] ?? "1";
        // The server address is the configured canonical host, or none: the Host header is whatever a caller sent,
        // and a cached copy naming a made-up host would send generated clients, and their keys, there.
        var canonical = HttpContext.RequestServices.GetRequiredService<IConfiguration>()["CanonicalHost"];
        var server = string.IsNullOrWhiteSpace(canonical) ? "" : "https://" + canonical.Trim().TrimEnd('/');
        Response.Headers.CacheControl = "public, max-age=3600";
        return Content(Blog.Core.Services.ApiDescription.BuildOpenApi(server, version), "application/json");
    }

    [HttpGet("categories")]
    public async Task<IActionResult> GetCategories()
    {
        // The site's shared set on a self-hosted site, whoever is signed in; the tenant's own in cloud mode.
        var userId = await HttpContext.RequestServices.GetRequiredService<Blog.Web.Services.SiteScope>().TaxonomyOwnerAsync(_tenantContext.IsResolved ? _tenantContext.UserId : Guid.Empty);
        return Ok(new { data = await _categories.GetAllAsync(userId) });
    }

    [HttpGet("tags")]
    public async Task<IActionResult> GetTags()
    {
        // The site's shared set on a self-hosted site, whoever is signed in; the tenant's own in cloud mode.
        var userId = await HttpContext.RequestServices.GetRequiredService<Blog.Web.Services.SiteScope>().TaxonomyOwnerAsync(_tenantContext.IsResolved ? _tenantContext.UserId : Guid.Empty);
        return Ok(new { data = await _tags.GetAllAsync(userId) });
    }

    [HttpGet("comments")]
    [Authorize(AuthenticationSchemes = Bearer)]
    public async Task<IActionResult> GetComments([FromQuery] Guid? postId, [FromQuery] int page = 1)
    {
        var result = await _comments.GetCommentsAsync(new CommentFilter
        {
            PostId = postId, Status = CommentStatus.Approved, Page = Math.Max(1, page), PageSize = 20
        });
        // The shape readers see on the page: never the commenter's email or IP address.
        var data = result.Items.Select(c => new { c.Id, c.PostId, c.PostSlug, c.ParentId, c.AuthorName, AuthorUrl = Blog.Core.Services.SafeUrl.HttpOrNull(c.AuthorUrl), c.Content, c.CreatedAt });
        return Ok(new { data, pagination = new { result.Page, result.PageSize, result.TotalItems, result.TotalPages } });
    }

    // There is no comment-posting endpoint (ADR-0033): readers comment through the post page, which runs the spam
    // gate, the comments-enabled check and the firewall reporting. The anonymous POST that skipped all three was removed.

    [HttpPatch("comments/{id}/approve")]
    [Authorize(AuthenticationSchemes = Bearer, Policy = "CanManageComments")]
    public async Task<IActionResult> ApproveComment(Guid id)
    {
        var comment = await _comments.GetByIdAsync(id);
        if (comment == null || !await Blog.Web.Services.CommentScope.AllowsAsync(User, comment, _posts)) return NotFound(new { statusCode = 404, error = "Comment not found." });
        await _comments.UpdateStatusAsync(id, CommentStatus.Approved);
        await _audit.LogAsync(AuditActions.CommentApproved, "Comment", id.ToString(), comment.AuthorName, newValues: "Approved through the API");
        return Ok(new { data = "Approved." });
    }

    [HttpDelete("comments/{id}")]
    [Authorize(AuthenticationSchemes = Bearer, Policy = "CanManageComments")]
    public async Task<IActionResult> DeleteComment(Guid id)
    {
        var comment = await _comments.GetByIdAsync(id);
        if (comment == null || !await Blog.Web.Services.CommentScope.AllowsAsync(User, comment, _posts)) return NotFound(new { statusCode = 404, error = "Comment not found." });
        await _comments.DeleteAsync(id);
        await _audit.LogAsync(AuditActions.CommentDeleted, "Comment", id.ToString(), comment.AuthorName, newValues: "Deleted through the API");
        return Ok(new { data = "Deleted." });
    }

    // There is no media upload endpoint: the one here only redirected to the Desk's upload, which needs a
    // signed-in browser and an anti-forgery token, so it could never work from the API (ADR-0033).

    [HttpGet("users/me")]
    [Authorize(AuthenticationSchemes = Bearer)]
    public async Task<IActionResult> GetMe()
    {
        var userId = Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
        var user = await _users.GetByIdAsync(userId);
        if (user == null) return NotFound();
        return Ok(new { data = new { user.Id, user.Email, user.DisplayName, user.Role, user.Bio, user.AvatarUrl } });
    }

    [HttpPut("users/me")]
    [Authorize(AuthenticationSchemes = Bearer)]
    public async Task<IActionResult> UpdateMe([FromBody] UpdateMeRequest req)
    {
        // A key is for content. The account's own details change only from a signed-in session.
        if (Blog.Web.Services.ApiKeyAuthenticator.IsKeyCaller(User))
            return StatusCode(StatusCodes.Status403Forbidden, new { statusCode = 403, error = "An API key cannot change account details. Sign in to edit your profile." });
        var userId = Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
        var user = await _users.GetByIdAsync(userId);
        if (user == null) return NotFound();

        user.DisplayName = req.DisplayName ?? user.DisplayName;
        user.Bio = req.Bio ?? user.Bio;
        if (req.Website is not null && !Blog.Core.Services.SafeUrl.IsEmptyOrHttp(req.Website))
            return BadRequest(new { statusCode = 400, error = "website: " + Blog.Core.Services.SafeUrl.Problem });
        user.Website = req.Website is null ? user.Website : Blog.Core.Services.SafeUrl.HttpOrNull(req.Website);
        await _users.UpdateAsync(user);
        await _audit.LogAsync(AuditActions.UserProfileUpdated, "User", userId.ToString(), user.DisplayName, newValues: "Profile updated through the API");
        return Ok(new { data = "Updated." });
    }
}

public record UpdateMeRequest(string? DisplayName, string? Bio, string? Website);

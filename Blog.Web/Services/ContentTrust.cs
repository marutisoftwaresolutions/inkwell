using System.Security.Claims;
using Blog.Core.Domain;
using Blog.Core.Services;

namespace Blog.Web.Services;

/// <summary>
/// Who may save a post or page body exactly as written. Only an administrator: they can already add
/// code to every page under Settings, so their HTML is theirs to write. Everyone else's body is
/// cleaned by <see cref="ContentHtml"/> before it is stored, in the Desk, through the API and the MCP
/// tools, when a copy is made and when an old revision is restored (a revision may predate this rule).
/// Every action that saves a body calls <see cref="Apply(ClaimsPrincipal, Post)"/> or the page overload
/// just before the save; ContentTrustTests fails when one does not.
/// </summary>
public static class ContentTrust
{
    /// <summary>What the Desk tells a writer when something was taken out of what they saved.</summary>
    public const string Notice = "Saved. Some HTML was removed: scripts, forms and attributes that run code can only be saved by an administrator.";

    public static bool MayWriteRawHtml(ClaimsPrincipal user) => user.IsInRole("Admin");

    /// <summary>Cleans the post's body unless the caller is an administrator. True when something was removed.</summary>
    public static bool Apply(ClaimsPrincipal user, Post post)
    {
        if (MayWriteRawHtml(user)) return false;
        post.Html = ContentHtml.Clean(post.Html, out var removed);
        return removed;
    }

    /// <summary>Cleans the page's body unless the caller is an administrator. True when something was removed.</summary>
    public static bool Apply(ClaimsPrincipal user, Page page)
    {
        if (MayWriteRawHtml(user)) return false;
        page.Content = ContentHtml.Clean(page.Content, out var removed);
        return removed;
    }
}

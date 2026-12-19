using System.Security.Claims;
using Blog.Core.Domain;
using Blog.Core.Interfaces;

namespace Blog.Web.Services;

/// <summary>
/// Whose comments a moderator may see and act on. Admins and Editors moderate every comment. An Author holds
/// <c>comments.manage</c> too, but only for comments on their own posts: before 1.1.1 an Author saw, approved
/// and deleted comments on everyone's posts, with each commenter's email and IP address, in the Desk and the API.
/// </summary>
public static class CommentScope
{
    /// <summary>Null when the caller moderates everything; otherwise the author whose posts they moderate.</summary>
    public static Guid? AuthorFor(ClaimsPrincipal user)
    {
        if (user.IsInRole("Admin") || user.IsInRole("Editor")) return null;
        return Guid.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : Guid.Empty;
    }

    /// <summary>True when the comment is on a post the caller may moderate.</summary>
    public static async Task<bool> AllowsAsync(ClaimsPrincipal user, Comment comment, IPostRepository posts)
    {
        var author = AuthorFor(user);
        if (author is null) return true;
        if (author == Guid.Empty) return false;
        return await posts.GetByIdAsync(comment.PostId, author) is not null;
    }
}

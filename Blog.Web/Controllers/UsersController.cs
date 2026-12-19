using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Blog.Core.Domain;
using Blog.Core.Interfaces;
using Blog.Core.Services;
using Blog.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Blog.Web.Controllers;

[Authorize(Roles = "Admin,Author")]
[Route("admin/users")]
public class UsersController : Controller
{
    private readonly IUserRepository _users;
    private readonly IRoleRepository _roles;
    private readonly AuditService _audit;

    public UsersController(IUserRepository users, IRoleRepository roles, AuditService audit)
    {
        _users = users;
        _roles = roles;
        _audit = audit;
    }

    [HttpGet("")]
    public async Task<IActionResult> Index(string? q, int page = 1)
    {
        var currentUserIdStr = User.FindFirstValue(System.Security.Claims.ClaimTypes.NameIdentifier);
        Guid? currentUserId = Guid.TryParse(currentUserIdStr, out var id) ? id : null;
        var isAdmin = User.IsInRole("Admin");

        var allUsers = await _users.GetAllUsersAsync();
        var users = isAdmin ? allUsers : allUsers.Where(u => u.CreatedByUserId == currentUserId).ToList();

        var allRoles = await _roles.GetAllRolesAsync();
        ViewBag.AllRoles = allRoles;

        var userRoles = new Dictionary<Guid, string>();
        foreach (var user in users)
        {
            var role = await _roles.GetRoleForUserAsync(user.Id);
            userRoles[user.Id] = role?.Name ?? user.Role ?? "None";
        }
        ViewBag.UserRoles = userRoles;

        ViewData["ListSearchPlaceholder"] = "Search users by name, email or role";
        return View(Blog.Web.Models.ListPaging.Apply(this, users, q, page, u => new[] { u.DisplayName, u.Username, u.Email, u.Role }));
    }

    [HttpPost("invite")]
    // Admin only, enforced here and not just by the view hiding the form: an Author who posted this by hand could
    // otherwise create an Admin, promote themselves or disable the owner.
    [Authorize(Policy = "AdminOnly")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Invite(string displayName, string email, string? password, string roleName)
    {
        if (string.IsNullOrWhiteSpace(displayName) || string.IsNullOrWhiteSpace(email))
        {
            TempData["Error"] = "Enter a display name and an email address.";
            return RedirectToAction("Index");
        }

        // The role must be one the site has. A free-text role used to be stored as typed: a role with no
        // permissions behind it (a dead account) or a spelling of "Admin" the policies did not expect.
        email = email.Trim();
        if (!email.Contains('@') || email.Length > 256)
        {
            TempData["Error"] = "Enter a valid email address.";
            return RedirectToAction("Index");
        }
        var inviteRole = string.IsNullOrWhiteSpace(roleName) ? null : await _roles.GetByNameAsync(roleName.Trim());
        if (inviteRole == null)
        {
            TempData["Error"] = "Choose one of the roles in the list.";
            return RedirectToAction("Index");
        }
        roleName = inviteRole.Name;

        // A blank password means "generate one for me": the admin never has to invent a
        // credential for someone else. Whatever is used is shown once on the next page.
        if (string.IsNullOrWhiteSpace(password))
        {
            password = PasswordGenerator.Generate();
        }
        else if (password.Length < PasswordGenerator.MinimumLength)
        {
            TempData["Error"] = $"Password must be at least {PasswordGenerator.MinimumLength} characters, or leave it blank to generate one.";
            return RedirectToAction("Index");
        }

        // Two people can share the part before the @ (sam@a.example, sam@b.example). The author page address and
        // the export's author login must still tell them apart, so the slug gets -2, -3 ... and a username already
        // in use takes the slug instead of being stored twice.
        var username = email.Split('@')[0].ToLower();
        var slug = await _users.GenerateUniqueSlugAsync(username);
        if ((await _users.GetAllUsersAsync()).Any(u => string.Equals(u.Username, username, StringComparison.OrdinalIgnoreCase)))
            username = slug;

        var currentUserIdStr = User.FindFirstValue(System.Security.Claims.ClaimTypes.NameIdentifier);
        Guid? createdByUserId = null;
        if (Guid.TryParse(currentUserIdStr, out var currentUserId))
        {
            createdByUserId = currentUserId;
        }

        var newUser = new User
        {
            Email = email,
            Username = username,
            DisplayName = displayName,
            Slug = slug,
            PasswordHash = Blog.Core.Services.PasswordHasher.Hash(password),
            Role = roleName,
            CreatedByUserId = createdByUserId,
            IsActive = true,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        try
        {
            var id = await _users.CreateAsync(newUser);

            await _roles.AssignRoleToUserAsync(id, inviteRole.Id);

            await _audit.LogAsync(AuditActions.UserInvited, "User", null, $"{displayName} ({email})",
                newValues: $"{{\"role\":\"{roleName}\"}}");
            TempData["Success"] = $"{displayName} has been added as {roleName}. They sign in with {email} and the password shown below.";
            // Shown exactly once by the Users view; TempData is consumed on that render, so a
            // refresh does not repeat it. Nothing is emailed.
            TempData["InvitePassword"] = password;
            TempData["InviteEmail"] = email;
        }
        catch (Microsoft.Data.SqlClient.SqlException ex)
            when (ex.Number == 2601 || ex.Number == 2627)
        {
            TempData["Error"] = ex.Message.Contains("username", StringComparison.OrdinalIgnoreCase)
                ? $"Username '{username}' is already taken."
                : $"An account with email '{email}' already exists.";
        }
        catch (Exception)
        {
            TempData["Error"] = "Something went wrong. Please try again.";
        }

        return RedirectToAction("Index");
    }

    [HttpPost("update-role")]
    [Authorize(Policy = "AdminOnly")]   // see Invite
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> UpdateRole(Guid userId, string roleName)
    {
        var user = await _users.GetByIdAsync(userId);
        if (user == null) return NotFound();

        var role = await _roles.GetByNameAsync(roleName);
        if (role == null)
        {
            TempData["Error"] = $"Role '{roleName}' not found. Please seed RBAC first.";
            return RedirectToAction("Index");
        }
        roleName = role.Name;
        if (Blog.Core.Services.LastAdminGuard.WouldRemoveLastAdmin(user, await _users.GetAllUsersAsync(), newRole: roleName))
        {
            TempData["Error"] = Blog.Core.Services.LastAdminGuard.Problem;
            return RedirectToAction("Index");
        }

        await _roles.AssignRoleToUserAsync(userId, role.Id);

        var oldRole = user.Role;
        user.Role = roleName;
        await _users.UpdateAsync(user);
        await _audit.LogAsync(AuditActions.UserRoleChanged, "User", userId.ToString(),
            user.DisplayName ?? user.Email,
            oldValues: $"{{\"role\":\"{oldRole}\"}}",
            newValues: $"{{\"role\":\"{roleName}\"}}");

        // A sign-in carries the role and permissions it was made with. End this user's sessions so the old role
        // cannot be used for the rest of an eight-hour session; they sign in again and get the new one.
        if (!string.Equals(oldRole, roleName, StringComparison.OrdinalIgnoreCase))
        {
            await _users.SetSessionsValidFromAsync(userId, Blog.Web.Services.DeskSessionValidator.CutOffNow());
            Blog.Web.Services.DeskSessionValidator.Forget(HttpContext.RequestServices.GetRequiredService<Microsoft.Extensions.Caching.Memory.IMemoryCache>(), userId);
        }

        TempData["Success"] = $"Role for {user.DisplayName ?? user.Email} updated to {roleName}.";
        TempData["Warning"] = "They have been signed out everywhere and will sign in again with the new role.";
        return RedirectToAction("Index");
    }

    [HttpPost("toggle-active")]
    [Authorize(Policy = "AdminOnly")]   // see Invite
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ToggleActive(Guid userId)
    {
        // Self-guard: disabling your own account signs you out with no way back in.
        var currentUserIdStr = User.FindFirstValue(System.Security.Claims.ClaimTypes.NameIdentifier);
        if (Guid.TryParse(currentUserIdStr, out var currentUserId) && currentUserId == userId)
        {
            TempData["Error"] = "You cannot disable your own account.";
            return RedirectToAction("Index");
        }

        var user = await _users.GetByIdAsync(userId);
        if (user == null) return NotFound();
        if (Blog.Core.Services.LastAdminGuard.WouldRemoveLastAdmin(user, await _users.GetAllUsersAsync(), newActive: !user.IsActive))
        {
            TempData["Error"] = Blog.Core.Services.LastAdminGuard.Problem;
            return RedirectToAction("Index");
        }

        user.IsActive = !user.IsActive;
        await _users.UpdateAsync(user);
        Blog.Web.Services.DeskSessionValidator.Forget(HttpContext.RequestServices.GetRequiredService<Microsoft.Extensions.Caching.Memory.IMemoryCache>(), userId);   // a disabled account is signed out on its next request
        await _audit.LogAsync(AuditActions.UserToggled, "User", userId.ToString(),
            user.DisplayName ?? user.Email,
            newValues: $"{{\"isActive\":{user.IsActive.ToString().ToLower()}}}");

        TempData["Success"] = $"{user.DisplayName ?? user.Email} is now {(user.IsActive ? "active" : "disabled")}.";
        return RedirectToAction("Index");
    }

    [HttpPost("delete")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Delete(Guid userId)
    {
        var targetUser = await _users.GetByIdAsync(userId);
        if (targetUser == null) return NotFound();

        var currentUserIdStr = User.FindFirstValue(System.Security.Claims.ClaimTypes.NameIdentifier);
        Guid? currentUserId = Guid.TryParse(currentUserIdStr, out var id) ? id : null;
        var isAdmin = User.IsInRole("Admin");

        // Authors cannot delete Admins or Editors
        if (targetUser.Role == "Admin" || targetUser.Role == "Editor")
        {
            if (!isAdmin)
            {
                TempData["Error"] = "You do not have permission to delete an Admin or Editor.";
                return RedirectToAction("Index");
            }
        }

        // Only Admin or the original creator can delete
        if (!isAdmin && targetUser.CreatedByUserId != currentUserId)
        {
            TempData["Error"] = "You can only delete users you have invited.";
            return RedirectToAction("Index");
        }

        if (currentUserId == userId)
        {
            TempData["Error"] = "You cannot delete yourself.";
            return RedirectToAction("Index");
        }

        if (Blog.Core.Services.LastAdminGuard.WouldRemoveLastAdmin(targetUser, await _users.GetAllUsersAsync(), deleting: true))
        {
            TempData["Error"] = Blog.Core.Services.LastAdminGuard.Problem;
            return RedirectToAction("Index");
        }

        await _users.DeleteAsync(userId);

        Blog.Web.Services.DeskSessionValidator.Forget(HttpContext.RequestServices.GetRequiredService<Microsoft.Extensions.Caching.Memory.IMemoryCache>(), userId);
        await _audit.LogAsync(AuditActions.UserDeleted, "User", userId.ToString(),
            targetUser.DisplayName ?? targetUser.Email);
        TempData["Success"] = $"{targetUser.DisplayName ?? targetUser.Email} has been deleted.";
        return RedirectToAction("Index");
    }

}

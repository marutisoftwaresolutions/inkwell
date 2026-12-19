using Blog.Core.Domain;

namespace Blog.Core.Services;

/// <summary>
/// A site must always keep one active Admin. Before 1.1.1 the only Admin could be demoted to Author by another
/// Admin, disabled, or deleted, and then nobody could reach Users, Settings or Security again without editing
/// the database. Each check answers "would this leave no active Admin?". Pure.
/// </summary>
public static class LastAdminGuard
{
    public const string Problem = "This is the site's only active Admin. Make another account an Admin first.";

    private static bool IsActiveAdmin(User u) => u.IsActive && string.Equals(u.Role, "Admin", StringComparison.OrdinalIgnoreCase);

    /// <summary>True when <paramref name="target"/> is the only active Admin among <paramref name="all"/>.</summary>
    public static bool IsLastActiveAdmin(User target, IEnumerable<User> all) =>
        IsActiveAdmin(target) && !all.Any(u => u.Id != target.Id && IsActiveAdmin(u));

    /// <summary>Changing the role away from Admin, disabling, or deleting would leave the site without one.</summary>
    public static bool WouldRemoveLastAdmin(User target, IEnumerable<User> all, string? newRole = null, bool? newActive = null, bool deleting = false)
    {
        if (!IsLastActiveAdmin(target, all)) return false;
        if (deleting) return true;
        if (newActive == false) return true;
        return newRole is not null && !string.Equals(newRole, "Admin", StringComparison.OrdinalIgnoreCase);
    }
}

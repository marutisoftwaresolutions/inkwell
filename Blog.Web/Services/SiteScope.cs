using Blog.Core.Interfaces;
using Blog.Core.Services;

namespace Blog.Web.Services;

/// <summary>
/// Request-side helper for <see cref="SiteScopeRules"/>: knows the deployment mode and the site owner, so a
/// controller asks one question ("whose taxonomy is this?") instead of repeating the cloud/self-hosted branch.
/// </summary>
public sealed class SiteScope
{
    private readonly IUserRepository _users;

    public SiteScope(IUserRepository users, IConfiguration config)
    {
        _users = users;
        IsCloudMode = string.Equals(config["DeploymentMode"], "Cloud", StringComparison.OrdinalIgnoreCase);
    }

    public bool IsCloudMode { get; }

    /// <summary>The account whose categories, tags and series <paramref name="actingUserId"/> works with.</summary>
    public async Task<Guid> TaxonomyOwnerAsync(Guid actingUserId)
    {
        if (IsCloudMode) return actingUserId;
        var owner = (await _users.GetFirstAdminAsync())?.Id;
        return SiteScopeRules.TaxonomyOwner(false, actingUserId, owner);
    }

    /// <summary>The author filter for a public listing of <paramref name="ownerId"/>'s site.</summary>
    public Guid? ListingAuthor(Guid ownerId) => SiteScopeRules.ListingAuthor(IsCloudMode, ownerId);
}

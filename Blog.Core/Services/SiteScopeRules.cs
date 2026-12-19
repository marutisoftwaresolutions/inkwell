namespace Blog.Core.Services;

/// <summary>
/// One site or many. A self-hosted Inkwell is <b>one site</b> with several writers: its categories, tags and series
/// belong to the site owner (the first active Admin), and its public listings (home, archives, search, feed,
/// sitemap, llms-full.txt) show every author's published posts. In cloud mode every account is its own site, so the
/// signed-in account owns its taxonomy and its listings show only its own posts.
/// <para>
/// Before 2026-12-13 a self-hosted site filtered every listing by the first Admin while the Desk filed each
/// writer's posts, tags, categories and series under that writer, so an Author's published post was reachable only
/// by its address and their tags answered 404 (E2E + VAPT pass, finding 3).
/// </para>
/// </summary>
public static class SiteScopeRules
{
    /// <summary>
    /// The author filter for a public listing: the tenant's account in cloud mode, nobody (every author) on a
    /// self-hosted site. An unresolved cloud tenant (<see cref="Guid.Empty"/>) is not narrowed, matching the
    /// previous behaviour for that case.
    /// </summary>
    public static Guid? ListingAuthor(bool cloudMode, Guid ownerId) =>
        cloudMode && ownerId != Guid.Empty ? ownerId : null;

    /// <summary>
    /// The account that owns the categories, tags and series a writer creates or picks from: themselves in cloud
    /// mode, the site owner on a self-hosted site. Falls back to the writer when the site has no active Admin.
    /// </summary>
    public static Guid TaxonomyOwner(bool cloudMode, Guid actingUserId, Guid? siteOwnerId) =>
        cloudMode || siteOwnerId is null || siteOwnerId == Guid.Empty ? actingUserId : siteOwnerId.Value;

    /// <summary>
    /// Who may create, rename, describe, move or delete categories, tags and series on the Categories, Tags and
    /// Series screens (on top of the categories.manage / tags.manage permission). On a self-hosted site the set is
    /// shared by every writer, so only Admins and Editors change it; an Author still adds tags to their own posts in
    /// the editor (as in WordPress, where managing categories is an Editor's job). In cloud mode the set is the
    /// account's own, so the permission alone decides, as before.
    /// </summary>
    public static bool MayManageSharedTaxonomy(bool cloudMode, bool isAdminOrEditor) => cloudMode || isAdminOrEditor;
}

-- DBScripts/2026-12-13_self-hosted-shared-taxonomy.sql
-- Change: a self-hosted site has ONE shared set of categories, tags and series, owned by the site owner
--         (the first active Admin). Every row filed under another account is handed to the site owner.
-- Why:    the Desk used to file each writer's categories, tags and series under that writer while the public
--         site read only the owner's, so an Author's tags answered 404 and their posts never reached an archive.
-- Scope:  SELF-HOSTED INSTALLS ONLY. Never run this on a database served with DeploymentMode = Cloud, where every
--         account is its own site.
-- Schema impact: NONE (data only). Slugs are unique across each whole table, so the reassignment cannot clash.
-- Automatic: the app runs the same statement at startup on self-hosted sites (SiteTaxonomyAdoption), so running
--            this script by hand is optional. Idempotent: a second run changes 0 rows.

-- BEGIN adoption (kept identical to SiteTaxonomyAdoption.Sql by SiteScopeTests)
DECLARE @Owner UNIQUEIDENTIFIER = (SELECT TOP 1 Id FROM Users WHERE Role = 'Admin' AND IsActive = 1 ORDER BY CreatedAt);
IF @Owner IS NOT NULL
BEGIN
    UPDATE Categories SET AuthorId = @Owner WHERE AuthorId IS NULL OR AuthorId <> @Owner;
    UPDATE Tags       SET AuthorId = @Owner WHERE AuthorId IS NULL OR AuthorId <> @Owner;
    UPDATE Series     SET AuthorId = @Owner WHERE AuthorId IS NULL OR AuthorId <> @Owner;
END
-- END adoption

PRINT 'Categories, tags and series now belong to the site owner.';

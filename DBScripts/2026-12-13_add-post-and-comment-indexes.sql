-- DBScripts/2026-12-13_add-post-and-comment-indexes.sql
-- Change: Four indexes on the content tables, which had none beyond their keys. Every public page
--         counted each listed post's comments with a scan of Comments, listed posts by status and
--         date with a scan of Posts, and joined tags and categories to posts with a scan of the link
--         tables. Harmless on a small site, slow on a large one.
--           IX_Comments_PostId_Status      the comments of a post, and the count shown on each card
--           IX_Posts_Status_PublishedAt    "published, newest first" for every listing, feed and sitemap
--           IX_PostTags_TagId              a tag's posts (the key starts with PostId, so this was a scan)
--           IX_PostCategories_CategoryId   a category's posts (the same)
-- Also applied by MigrationService on startup and created by init.sql on a fresh install.
-- Safe to run more than once. Building them is quick on a blog-sized database (they are not on the
-- high-volume tables PageViews or CrawlerVisits).

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID('Comments') AND name = 'IX_Comments_PostId_Status')
BEGIN
    CREATE INDEX IX_Comments_PostId_Status ON Comments (PostId, Status) INCLUDE (CreatedAt);
    PRINT '  [+] IX_Comments_PostId_Status created.';
END
ELSE
    PRINT '  [=] IX_Comments_PostId_Status already exists, skipped.';

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID('Posts') AND name = 'IX_Posts_Status_PublishedAt')
BEGIN
    CREATE INDEX IX_Posts_Status_PublishedAt ON Posts (Status, PublishedAt DESC) INCLUDE (AuthorId, ScheduledAt, Visibility);
    PRINT '  [+] IX_Posts_Status_PublishedAt created.';
END
ELSE
    PRINT '  [=] IX_Posts_Status_PublishedAt already exists, skipped.';

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID('PostTags') AND name = 'IX_PostTags_TagId')
BEGIN
    CREATE INDEX IX_PostTags_TagId ON PostTags (TagId);
    PRINT '  [+] IX_PostTags_TagId created.';
END
ELSE
    PRINT '  [=] IX_PostTags_TagId already exists, skipped.';

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID('PostCategories') AND name = 'IX_PostCategories_CategoryId')
BEGIN
    CREATE INDEX IX_PostCategories_CategoryId ON PostCategories (CategoryId);
    PRINT '  [+] IX_PostCategories_CategoryId created.';
END
ELSE
    PRINT '  [=] IX_PostCategories_CategoryId already exists, skipped.';

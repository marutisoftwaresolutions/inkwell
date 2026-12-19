using Blog.Core.Domain;
using Blog.Core.Interfaces;
using Dapper;

namespace Blog.Infrastructure.Data.Repositories;

public class PostRepository : IPostRepository
{
    private readonly DapperContext _ctx;

    private class PostCategoryDto
    {
        public Guid PostId { get; set; }
        public Guid Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public string Slug { get; set; } = string.Empty;
    }

    private class PostTagDto
    {
        public Guid PostId { get; set; }
        public Guid Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public string Slug { get; set; } = string.Empty;
    }

    public PostRepository(DapperContext ctx) => _ctx = ctx;

    public async Task<PagedResult<Post>> GetPostsAsync(PostFilter filter)
    {
        using var conn = _ctx.CreateConnection();

        var where = new List<string> { "1=1" };
        var p = new DynamicParameters();

        // A list of "everything" does not include the Trash; only asking for the Trash shows it.
        if (!filter.Status.HasValue) where.Add("p.Status <> 'Trashed'");
        if (filter.Status.HasValue)
        {
            if (filter.Status.Value == PostStatus.Published)
            {
                where.Add("(p.Status = 'Published' AND p.PublishedAt <= SYSUTCDATETIME() OR (p.Status = 'Scheduled' AND p.ScheduledAt <= SYSUTCDATETIME()))");
                if (!filter.IncludeUnlisted) where.Add(Blog.Core.Services.PostVisibility.ListedSql("p"));
            }
            else
            {
                where.Add("p.Status = @Status");
                p.Add("Status", filter.Status.Value.ToString());
            }
        }
        if (filter.AuthorId.HasValue)
        {
            where.Add("p.AuthorId = @AuthorId");
            p.Add("AuthorId", filter.AuthorId.Value);
        }
        // Every word must be found in the title or the text; wildcards a reader typed are matched literally.
        var orderBy = "COALESCE(p.PublishedAt, p.UpdatedAt, p.CreatedAt) DESC";
        if (!string.IsNullOrWhiteSpace(filter.Search))
        {
            var terms = Blog.Core.Services.SearchTerms.Parse(filter.Search);
            var score = new List<string>();
            for (var i = 0; i < terms.Count; i++)
            {
                where.Add($"(p.Title LIKE @s{i} ESCAPE '\\' OR p.Plaintext LIKE @s{i} ESCAPE '\\')");
                p.Add($"s{i}", Blog.Core.Services.SearchTerms.Like(terms[i]));
                score.Add($"CASE WHEN p.Title LIKE @s{i} ESCAPE '\\' THEN 20 ELSE 0 END + CASE WHEN p.MetaDescription LIKE @s{i} ESCAPE '\\' THEN 5 ELSE 0 END + CASE WHEN p.Plaintext LIKE @s{i} ESCAPE '\\' THEN 1 ELSE 0 END");
            }
            if (filter.RankBySearch)
            {
                p.Add("phrase", Blog.Core.Services.SearchTerms.Like(Blog.Core.Services.SearchTerms.Phrase(filter.Search)));
                orderBy = $"(CASE WHEN p.Title LIKE @phrase ESCAPE '\\' THEN 100 ELSE 0 END + {string.Join(" + ", score)}) DESC, " + orderBy;
            }
        }
        if (filter.CategoryId.HasValue)
        {
            where.Add("EXISTS (SELECT 1 FROM PostCategories pc WHERE pc.PostId = p.Id AND pc.CategoryId = @CategoryId)");
            p.Add("CategoryId", filter.CategoryId.Value);
        }
        if (filter.Categories != null && filter.Categories.Any())
        {
            where.Add("EXISTS (SELECT 1 FROM PostCategories pc JOIN Categories c ON pc.CategoryId = c.Id WHERE pc.PostId = p.Id AND c.Slug IN @Categories)");
            p.Add("Categories", filter.Categories);
        }

        if (filter.TagId.HasValue)
        {
            where.Add("EXISTS (SELECT 1 FROM PostTags pt WHERE pt.PostId = p.Id AND pt.TagId = @TagId)");
            p.Add("TagId", filter.TagId.Value);
        }
        if (filter.Tags != null && filter.Tags.Any())
        {
            where.Add("EXISTS (SELECT 1 FROM PostTags pt JOIN Tags t ON pt.TagId = t.Id WHERE pt.PostId = p.Id AND t.Slug IN @Tags)");
            p.Add("Tags", filter.Tags);
        }

        var whereClause = string.Join(" AND ", where);
        long offset;
        (filter.Page, filter.PageSize, offset) = Blog.Core.Services.Paging.Normalize(filter.Page, filter.PageSize);
        p.Add("Offset", offset);
        p.Add("PageSize", filter.PageSize);

        var countSql = $"SELECT COUNT(*) FROM Posts p WHERE {whereClause}";
        var totalItems = await conn.ExecuteScalarAsync<int>(countSql, p);

        // SQL Server paging: OFFSET / FETCH NEXT
        var columns = filter.Columns switch
        {
            PostColumns.UrlsOnly => "p.Id, p.Slug, p.Title, p.Status, p.UpdatedAt, p.PublishedAt, p.CreatedAt, p.ScheduledAt, p.FeatureImage, p.OgImage",
            PostColumns.WithoutBody => await ColumnsWithoutBodyAsync(conn) + @", u.DisplayName as AuthorName, COALESCE(u.ProfileImage, u.AvatarUrl) as AvatarUrl, u.Credentials as AuthorCredentials, u.Specialty as AuthorSpecialty,
                   (SELECT COUNT(*) FROM Comments c WHERE c.PostId = p.Id AND c.Status = 'Approved') as CommentCount",
            _ => @"p.*, u.DisplayName as AuthorName, COALESCE(u.ProfileImage, u.AvatarUrl) as AvatarUrl, u.Credentials as AuthorCredentials, u.Specialty as AuthorSpecialty,
                   (SELECT COUNT(*) FROM Comments c WHERE c.PostId = p.Id AND c.Status = 'Approved') as CommentCount",
        };
        var sql = $@"
            SELECT {columns}
            FROM Posts p
            LEFT JOIN Users u ON u.Id = p.AuthorId
            WHERE {whereClause}
            ORDER BY {orderBy}
            OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY";

        var posts = (await conn.QueryAsync<Post>(sql, p)).ToList();

        if (posts.Any() && filter.Columns != PostColumns.UrlsOnly)
        {
            var postIds = posts.Select(post => post.Id).ToList();

            var postCategories = (await conn.QueryAsync<PostCategoryDto>(@"
                SELECT pc.PostId, c.Id, c.Name, c.Slug
                FROM Categories c
                INNER JOIN PostCategories pc ON pc.CategoryId = c.Id
                WHERE pc.PostId IN @PostIds", new { PostIds = postIds })).ToList();

            var postTags = (await conn.QueryAsync<PostTagDto>(@"
                SELECT pt.PostId, t.Id, t.Name, t.Slug
                FROM Tags t
                INNER JOIN PostTags pt ON pt.TagId = t.Id
                WHERE pt.PostId IN @PostIds", new { PostIds = postIds })).ToList();

            foreach (var post in posts)
            {
                post.Categories = postCategories
                    .Where(c => c.PostId == post.Id)
                    .Select(c => new Category { Id = c.Id, Name = c.Name, Slug = c.Slug })
                    .ToList();
                post.Tags = postTags
                    .Where(t => t.PostId == post.Id)
                    .Select(t => new Tag { Id = t.Id, Name = t.Name, Slug = t.Slug })
                    .ToList();
            }
        }

        return new PagedResult<Post>
        {
            Items = posts,
            TotalItems = totalItems,
            Page = filter.Page,
            PageSize = filter.PageSize
        };
    }

    public async Task<IReadOnlyList<Post>> GetScheduledReachedAsync(DateTime fromUtc, DateTime toUtc)
    {
        using var conn = _ctx.CreateConnection();
        var rows = await conn.QueryAsync<Post>(@"
            SELECT Id, Title, Slug, AuthorId, Status, ScheduledAt, PublishedAt, UpdatedAt, MetaDescription
              FROM Posts
             WHERE Status = 'Scheduled' AND ScheduledAt > @From AND ScheduledAt <= @To;",
            new { From = fromUtc, To = toUtc });
        return rows.ToList();
    }

    public async Task SetWorkflowAsync(Guid id, PostStatus status, string? reviewNote, DateTime? reviewRequestedAt, DateTime? publishedAt)
    {
        using var conn = _ctx.CreateConnection();
        await conn.ExecuteAsync(@"
            UPDATE Posts
               SET Status = @Status, ReviewNote = @ReviewNote, ReviewRequestedAt = @ReviewRequestedAt,
                   PublishedAt = COALESCE(PublishedAt, @PublishedAt), UpdatedAt = SYSUTCDATETIME()
             WHERE Id = @Id;",
            new { Id = id, Status = status.ToString(), ReviewNote = reviewNote, ReviewRequestedAt = reviewRequestedAt, PublishedAt = publishedAt });
    }

    public async Task<IReadOnlyList<Post>> GetReviewQueueAsync(int take, Guid? authorId = null)
    {
        using var conn = _ctx.CreateConnection();
        var rows = await conn.QueryAsync<Post>(@"
            SELECT TOP (@Take) p.Id, p.Title, p.Slug, p.AuthorId, p.Status, p.ReviewRequestedAt, p.UpdatedAt, u.DisplayName AS AuthorName
              FROM Posts p
              LEFT JOIN Users u ON u.Id = p.AuthorId
             WHERE p.Status = 'InReview'" + (authorId.HasValue ? " AND p.AuthorId = @AuthorId" : "") + @"
             ORDER BY COALESCE(p.ReviewRequestedAt, p.UpdatedAt), p.Id;",
            new { Take = take, AuthorId = authorId });
        return rows.ToList();
    }

    public async Task<IReadOnlyList<Blog.Core.Services.ContentCalendar.Source>> GetCalendarAsync(DateTime fromUtc, DateTime toUtc, Guid? authorId = null)
    {
        using var conn = _ctx.CreateConnection();
        // Status is stored as the enum's name. A published post sits on its publish date; anything else on its
        // scheduled (or planned) date.
        var rows = await conn.QueryAsync<(Guid Id, string Title, string Slug, string Status, DateTime? PublishedAt, DateTime? ScheduledAt)>(@"
            SELECT Id, COALESCE(Title, '') AS Title, COALESCE(Slug, '') AS Slug, Status, PublishedAt, ScheduledAt
              FROM Posts
             WHERE (@AuthorId IS NULL OR AuthorId = @AuthorId)
               AND ((Status = 'Published' AND PublishedAt >= @FromUtc AND PublishedAt < @ToUtc)
                 OR (Status IN ('Scheduled', 'Draft', 'InReview', 'NeedsChanges') AND ScheduledAt >= @FromUtc AND ScheduledAt < @ToUtc))",
            new { FromUtc = fromUtc, ToUtc = toUtc, AuthorId = authorId });
        return rows.Select(r => new Blog.Core.Services.ContentCalendar.Source(r.Id, r.Title, r.Slug,
                Enum.TryParse<PostStatus>(r.Status, out var s) ? s : PostStatus.Draft, r.PublishedAt, r.ScheduledAt))
            .ToList();
    }

    public async Task<Post?> GetByIdAsync(Guid id, Guid? authorId = null)
    {
        using var conn = _ctx.CreateConnection();

        var sql = @"
            SELECT p.*, u.DisplayName as AuthorName, COALESCE(u.ProfileImage, u.AvatarUrl) as AvatarUrl, u.Credentials as AuthorCredentials, u.Specialty as AuthorSpecialty
            FROM Posts p
            LEFT JOIN Users u ON u.Id = p.AuthorId
            WHERE p.Id = @Id" + (authorId.HasValue ? " AND p.AuthorId = @AuthorId" : "");

        var post = await conn.QueryFirstOrDefaultAsync<Post>(sql, new { Id = id, AuthorId = authorId });

        if (post != null)
        {
            post.Categories = (await conn.QueryAsync<Category>(@"
                SELECT c.* FROM Categories c
                INNER JOIN PostCategories pc ON pc.CategoryId = c.Id
                WHERE pc.PostId = @PostId", new { PostId = id })).ToList();

            post.Tags = (await conn.QueryAsync<Tag>(@"
                SELECT t.* FROM Tags t
                INNER JOIN PostTags pt ON pt.TagId = t.Id
                WHERE pt.PostId = @PostId", new { PostId = id })).ToList();
        }
        return post;
    }

    public async Task<Post?> GetBySlugAsync(string slug, Guid? authorId = null)
    {
        using var conn = _ctx.CreateConnection();
        var sql = @"
            SELECT p.*, u.DisplayName as AuthorName, COALESCE(u.ProfileImage, u.AvatarUrl) as AvatarUrl, u.Credentials as AuthorCredentials, u.Specialty as AuthorSpecialty,
                   (SELECT COUNT(*) FROM Comments c WHERE c.PostId = p.Id AND c.Status = 'Approved') as CommentCount
            FROM Posts p
            LEFT JOIN Users u ON u.Id = p.AuthorId
            WHERE p.Slug = @Slug" + (authorId.HasValue ? " AND p.AuthorId = @AuthorId" : "");

        var post = await conn.QueryFirstOrDefaultAsync<Post>(sql, new { Slug = slug, AuthorId = authorId });

        if (post != null)
        {
            post.Categories = (await conn.QueryAsync<Category>(@"
                SELECT c.* FROM Categories c
                INNER JOIN PostCategories pc ON pc.CategoryId = c.Id
                WHERE pc.PostId = @PostId", new { PostId = post.Id })).ToList();

            post.Tags = (await conn.QueryAsync<Tag>(@"
                SELECT t.* FROM Tags t
                INNER JOIN PostTags pt ON pt.TagId = t.Id
                WHERE pt.PostId = @PostId", new { PostId = post.Id })).ToList();
        }
        return post;
    }

    public async Task<Guid> CreateAsync(Post post)
    {
        using var conn = _ctx.CreateConnection();
        if (post.Id == Guid.Empty) post.Id = Guid.NewGuid();
        if (post.Uuid == Guid.Empty) post.Uuid = Guid.NewGuid();

        return await conn.ExecuteScalarAsync<Guid>(@"
            INSERT INTO Posts (Id, Uuid, Title, Slug, Html, Plaintext, Type, Visibility, FeatureImage,
                               MetaTitle, MetaDescription, CanonicalUrl, OgImage, OgTitle, OgDescription,
                               TwitterImage, TwitterTitle, TwitterDescription,
                               AuthorId, Status, PublishedAt, LastVerifiedAt, NextReviewAt, ScheduledAt,
                               AllowComments, FaqJson, RoundupJson, KeyFactsJson, HowToJson, AnswerCapsule, Markdown, EditorMode, CustomFieldsJson, CreatedAt, UpdatedAt)
            OUTPUT INSERTED.Id
            VALUES (@Id, @Uuid, @Title, @Slug, @Html, @Plaintext, @Type, @Visibility, @FeatureImage,
                    @MetaTitle, @MetaDescription, @CanonicalUrl, @OgImage, @OgTitle, @OgDescription,
                    @TwitterImage, @TwitterTitle, @TwitterDescription,
                    @AuthorId, @Status, @PublishedAt, @LastVerifiedAt, @NextReviewAt, @ScheduledAt,
                    @AllowComments, @FaqJson, @RoundupJson, @KeyFactsJson, @HowToJson, @AnswerCapsule, @Markdown, @EditorMode, @CustomFieldsJson, @CreatedAt, @UpdatedAt)",
            new
            {
                post.Id, post.Uuid, post.Title, post.Slug, post.Html, post.Plaintext, post.Type, post.Visibility, post.FeatureImage,
                post.MetaTitle, post.MetaDescription, post.CanonicalUrl, post.OgImage, post.OgTitle, post.OgDescription,
                post.TwitterImage, post.TwitterTitle, post.TwitterDescription,
                post.AuthorId, Status = post.Status.ToString(),
                post.PublishedAt, post.LastVerifiedAt, post.NextReviewAt, post.ScheduledAt,
                post.AllowComments, post.FaqJson, post.RoundupJson, post.KeyFactsJson, post.HowToJson, post.AnswerCapsule,
                post.Markdown, EditorMode = Blog.Core.Services.EditorModes.Normalize(post.EditorMode), post.CustomFieldsJson,
                CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
            });
    }

    public async Task UpdateAsync(Post post)
    {
        using var conn = _ctx.CreateConnection();
        await conn.ExecuteAsync(@"
            UPDATE Posts SET
                Title = @Title, Slug = @Slug, Html = @Html, Plaintext = @Plaintext,
                Type = @Type, Visibility = @Visibility, FeatureImage = @FeatureImage,
                MetaTitle = @MetaTitle, MetaDescription = @MetaDescription, CanonicalUrl = @CanonicalUrl,
                OgImage = @OgImage, OgTitle = @OgTitle, OgDescription = @OgDescription,
                TwitterImage = @TwitterImage, TwitterTitle = @TwitterTitle, TwitterDescription = @TwitterDescription,
                Status = @Status, PublishedAt = @PublishedAt, LastVerifiedAt = @LastVerifiedAt,
                NextReviewAt = @NextReviewAt, ScheduledAt = @ScheduledAt,
                AllowComments = @AllowComments, FaqJson = @FaqJson, RoundupJson = @RoundupJson, KeyFactsJson = @KeyFactsJson, HowToJson = @HowToJson, AnswerCapsule = @AnswerCapsule,
                Markdown = @Markdown, EditorMode = @EditorMode, CustomFieldsJson = @CustomFieldsJson,
                UpdatedAt = @UpdatedAt
            WHERE Id = @Id AND AuthorId = @AuthorId",
            new
            {
                post.Title, post.Slug, post.Html, post.Plaintext, post.Type, post.Visibility, post.FeatureImage,
                post.MetaTitle, post.MetaDescription, post.CanonicalUrl, post.OgImage, post.OgTitle, post.OgDescription,
                post.TwitterImage, post.TwitterTitle, post.TwitterDescription,
                Status = post.Status.ToString(),
                post.PublishedAt, post.LastVerifiedAt, post.NextReviewAt, post.ScheduledAt,
                post.AllowComments, post.FaqJson, post.RoundupJson, post.KeyFactsJson, post.HowToJson, post.AnswerCapsule,
                post.Markdown, EditorMode = Blog.Core.Services.EditorModes.Normalize(post.EditorMode), post.CustomFieldsJson,
                UpdatedAt = DateTime.UtcNow, post.Id, post.AuthorId
            });
    }

    public async Task DeleteAsync(Guid id, Guid? authorId = null)
    {
        using var conn = _ctx.CreateConnection();
        if (authorId.HasValue)
        {
            var ownsPost = await conn.ExecuteScalarAsync<int>("SELECT COUNT(1) FROM Posts WHERE Id = @Id AND AuthorId = @AuthorId", new { Id = id, AuthorId = authorId.Value });
            if (ownsPost == 0) return;
        }

        await conn.ExecuteAsync("DELETE FROM PostCategories WHERE PostId = @Id", new { Id = id });
        await conn.ExecuteAsync("DELETE FROM PostTags WHERE PostId = @Id", new { Id = id });
        await conn.ExecuteAsync("DELETE FROM Comments WHERE PostId = @Id", new { Id = id });
        await conn.ExecuteAsync("DELETE FROM Posts WHERE Id = @Id", new { Id = id });
    }

    public async Task<int> AddViewCountsAsync(IReadOnlyList<Blog.Core.Services.PostViewCount> counts)
    {
        if (counts.Count == 0) return 0;
        using var conn = _ctx.CreateConnection();
        // An empty owner (single-site mode) matches the slug alone; a tenant also matches on its posts.
        // Only posts readers can see (the public listing's rule), so a beacon from an anonymous preview
        // of a draft counts nothing.
        return await conn.ExecuteAsync(@"
            UPDATE Posts SET ViewCount = COALESCE(ViewCount, 0) + @Views   -- posts inserted before DF_Posts_ViewCount started at NULL
            WHERE Slug = @Slug
              AND (Status = 'Published' OR (Status = 'Scheduled' AND ScheduledAt <= SYSUTCDATETIME()))
              AND (@OwnerId = '00000000-0000-0000-0000-000000000000' OR AuthorId = @OwnerId)",
            counts.Select(c => new { c.Views, c.Slug, c.OwnerId }));
    }

    public async Task<bool> SlugExistsAsync(string slug, Guid? excludeId = null)
    {
        using var conn = _ctx.CreateConnection();
        var sql = excludeId.HasValue
            ? "SELECT COUNT(1) FROM Posts WHERE Slug = @Slug AND Id != @ExcludeId"
            : "SELECT COUNT(1) FROM Posts WHERE Slug = @Slug";
        return await conn.ExecuteScalarAsync<int>(sql, new { Slug = slug, ExcludeId = excludeId }) > 0;
    }

    public async Task<bool> TryMarkNewsletterDraftedAsync(Guid postId)
    {
        using var conn = _ctx.CreateConnection();
        return await conn.ExecuteAsync(
            "UPDATE Posts SET NewsletterDraftedAt = SYSUTCDATETIME() WHERE Id = @postId AND NewsletterDraftedAt IS NULL", new { postId }) == 1;
    }

    public async Task ClearNewsletterDraftedAsync(Guid postId)
    {
        using var conn = _ctx.CreateConnection();
        await conn.ExecuteAsync("UPDATE Posts SET NewsletterDraftedAt = NULL WHERE Id = @postId", new { postId });
    }

    // The Posts columns other than the article itself, read from the database once per process: a column added by a
    // later release is included without anyone having to remember this list. The schema is upgraded before the site
    // serves its first page, so the list cannot be read too early.
    private static readonly string[] BodyColumns = ["Html", "Markdown"];
    private static string? _columnsWithoutBody;

    private static async Task<string> ColumnsWithoutBodyAsync(System.Data.IDbConnection conn)
    {
        if (_columnsWithoutBody is { } known) return known;
        var names = await conn.QueryAsync<string>(
            "SELECT name FROM sys.columns WHERE object_id = OBJECT_ID('dbo.Posts') ORDER BY column_id");
        var list = string.Join(", ", names.Where(n => !BodyColumns.Contains(n, StringComparer.OrdinalIgnoreCase)).Select(n => "p.[" + n.Replace("]", "]]") + "]"));
        return _columnsWithoutBody = list.Length > 0 ? list : "p.*";
    }

    public async Task<int> GetTotalCountAsync(PostStatus? status = null, Guid? authorId = null)
    {
        using var conn = _ctx.CreateConnection();
        var sql = "SELECT COUNT(*) FROM Posts WHERE 1=1";
        if (!status.HasValue) sql += " AND Status <> 'Trashed'";
        if (status.HasValue)
        {
            if (status.Value == PostStatus.Published)
                sql += " AND (Status = 'Published' OR (Status = 'Scheduled' AND ScheduledAt <= SYSUTCDATETIME()))";
            else
                sql += " AND Status = @Status";
        }
        else
        {
            sql += " AND Status <> 'Trashed'";
        }

        if (authorId.HasValue) sql += " AND AuthorId = @AuthorId";

        return await conn.ExecuteScalarAsync<int>(sql, new { Status = status?.ToString(), AuthorId = authorId });
    }

    public async Task<List<Post>> GetMostReadAsync(int count, Guid? authorId = null)
    {
        using var conn = _ctx.CreateConnection();
        // The same "is it public right now" test every reader list uses (GetPostsAsync), with only the columns a
        // short list shows: a sidebar of four titles has no use for four article bodies.
        var sql = @"
            SELECT TOP(@Count) p.Id, p.Title, p.Slug, p.FeatureImage, p.PublishedAt, p.UpdatedAt, p.CreatedAt, p.ViewCount, p.AuthorId, p.Status, p.Visibility
            FROM Posts p
            WHERE (p.Status = 'Published' AND p.PublishedAt <= SYSUTCDATETIME() OR (p.Status = 'Scheduled' AND p.ScheduledAt <= SYSUTCDATETIME()))
              AND " + Blog.Core.Services.PostVisibility.ListedSql("p") + (authorId.HasValue ? " AND p.AuthorId = @AuthorId" : "") + @"
            ORDER BY p.ViewCount DESC, COALESCE(p.PublishedAt, p.CreatedAt) DESC";
        return (await conn.QueryAsync<Post>(sql, new { Count = Math.Clamp(count, 1, 50), AuthorId = authorId })).ToList();
    }

    public async Task<List<Post>> GetRecentPostsAsync(int count = 5, Guid? authorId = null)
    {
        using var conn = _ctx.CreateConnection();
        var sql = @"
            SELECT TOP(@Count) p.*, u.DisplayName as AuthorName
            FROM Posts p
            LEFT JOIN Users u ON u.Id = p.AuthorId
            WHERE p.Status <> 'Trashed'";

        if (authorId.HasValue)
            sql += " AND p.AuthorId = @AuthorId";

        sql += " ORDER BY p.CreatedAt DESC";

        var posts = (await conn.QueryAsync<Post>(sql, new { Count = count, AuthorId = authorId })).ToList();

        if (posts.Any())
        {
            var postIds = posts.Select(post => post.Id).ToList();

            var postCategories = (await conn.QueryAsync<PostCategoryDto>(@"
                SELECT pc.PostId, c.Id, c.Name, c.Slug
                FROM Categories c
                INNER JOIN PostCategories pc ON pc.CategoryId = c.Id
                WHERE pc.PostId IN @PostIds", new { PostIds = postIds })).ToList();

            var postTags = (await conn.QueryAsync<PostTagDto>(@"
                SELECT pt.PostId, t.Id, t.Name, t.Slug
                FROM Tags t
                INNER JOIN PostTags pt ON pt.TagId = t.Id
                WHERE pt.PostId IN @PostIds", new { PostIds = postIds })).ToList();

            foreach (var post in posts)
            {
                post.Categories = postCategories
                    .Where(c => c.PostId == post.Id)
                    .Select(c => new Category { Id = c.Id, Name = c.Name, Slug = c.Slug })
                    .ToList();
                post.Tags = postTags
                    .Where(t => t.PostId == post.Id)
                    .Select(t => new Tag { Id = t.Id, Name = t.Name, Slug = t.Slug })
                    .ToList();
            }
        }

        return posts;
    }

    public async Task<List<Post>> GetRelatedPostsAsync(Guid postId, List<Guid> categoryIds, List<Guid> tagIds, int count = 3)
    {
        using var conn = _ctx.CreateConnection();
        var p = new DynamicParameters();
        p.Add("PostId", postId);
        p.Add("Count", count);

        // Relevance score for topic-cluster internal linking: a shared category weighs more than a
        // shared tag. Posts with no overlap score 0 and act as a recency backfill, so the See-Also /
        // Related module is always populated (maximises internal-link density) while the most
        // topically-relevant posts still rank first. (Previously matched on ANY shared category/tag
        // and ordered purely by recency — thin clusters and sometimes an empty module.)
        var scoreTerms = new List<string>();
        if (categoryIds.Any())
        {
            scoreTerms.Add("(SELECT COUNT(*) FROM PostCategories pc WHERE pc.PostId = p.Id AND pc.CategoryId IN @CategoryIds) * 3");
            p.Add("CategoryIds", categoryIds);
        }
        if (tagIds.Any())
        {
            scoreTerms.Add("(SELECT COUNT(*) FROM PostTags pt WHERE pt.PostId = p.Id AND pt.TagId IN @TagIds)");
            p.Add("TagIds", tagIds);
        }
        // When the post has no categories or tags, there is no relevance term. Emitting a constant
        // ("ORDER BY (0) DESC") is invalid — SQL Server treats a bare integer in ORDER BY as an ordinal
        // column position (0 is out of range → runtime error), so fall back to pure recency ordering.
        var orderBy = scoreTerms.Any()
            ? $"ORDER BY ({string.Join(" + ", scoreTerms)}) DESC, p.PublishedAt DESC"
            : "ORDER BY p.PublishedAt DESC";

        var sql = $@"
            SELECT TOP(@Count) p.*, u.DisplayName as AuthorName, COALESCE(u.ProfileImage, u.AvatarUrl) as AvatarUrl,
                u.Credentials as AuthorCredentials, u.Specialty as AuthorSpecialty
            FROM Posts p
            LEFT JOIN Users u ON u.Id = p.AuthorId
            WHERE p.Id != @PostId
              AND (p.Status = 'Published' OR (p.Status = 'Scheduled' AND p.ScheduledAt <= SYSUTCDATETIME()))
              AND (p.Visibility IS NULL OR p.Visibility <> 'unlisted')
            {orderBy}";

        return (await conn.QueryAsync<Post>(sql, p)).ToList();
    }

    public async Task AssignCategoriesAsync(Guid postId, List<Guid> categoryIds)
    {
        using var conn = _ctx.CreateConnection();
        await conn.ExecuteAsync("DELETE FROM PostCategories WHERE PostId = @PostId", new { PostId = postId });
        foreach (var catId in categoryIds)
            await conn.ExecuteAsync(
                // Only a category that exists: an unknown id is skipped instead of failing on the foreign key half way through.
                @"INSERT INTO PostCategories (PostId, CategoryId)
                  SELECT @PostId, c.Id FROM Categories c
                   WHERE c.Id = @CategoryId AND NOT EXISTS (SELECT 1 FROM PostCategories WHERE PostId = @PostId AND CategoryId = @CategoryId)",
                new { PostId = postId, CategoryId = catId });
    }

    public async Task AssignTagsAsync(Guid postId, List<Guid> tagIds)
    {
        using var conn = _ctx.CreateConnection();
        await conn.ExecuteAsync("DELETE FROM PostTags WHERE PostId = @PostId", new { PostId = postId });
        foreach (var tagId in tagIds)
            await conn.ExecuteAsync(
                "IF NOT EXISTS (SELECT 1 FROM PostTags WHERE PostId=@PostId AND TagId=@TagId) INSERT INTO PostTags (PostId, TagId) VALUES (@PostId, @TagId)",
                new { PostId = postId, TagId = tagId });
    }
}

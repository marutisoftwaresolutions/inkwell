using Blog.Core.Domain;
using Blog.Core.Interfaces;
using Dapper;

namespace Blog.Infrastructure.Data.Repositories;

public class TagRepository : ITagRepository
{
    private readonly DapperContext _ctx;
    public TagRepository(DapperContext ctx) => _ctx = ctx;

    // Per-request memo. Repositories are registered per request (scoped), so this never outlives one request or crosses
    // users. A public page asked for the tags more than once several times (the controller, the layout, the navbar and the footer
    // each did); now the first asks the database and the rest reuse it. Any write through this repository clears it.
    // Each caller gets its own list, so adding to or removing from it changes nothing for the next.
    private readonly Dictionary<(Guid, bool), List<Tag>> _lists = new();
    private void Changed() => _lists.Clear();

    private async Task<List<Tag>> Memo(Guid authorId, bool publicOnly, Func<Task<List<Tag>>> load)
    {
        if (!_lists.TryGetValue((authorId, publicOnly), out var list)) _lists[(authorId, publicOnly)] = list = await load();
        return new List<Tag>(list);
    }

    public Task<List<Tag>> GetAllAsync(Guid authorId) => Memo(authorId, false, () => GetAllAsyncUncached(authorId));

    private async Task<List<Tag>> GetAllAsyncUncached(Guid authorId)
    {
        using var conn = _ctx.CreateConnection();
        var sql = @"
            SELECT t.Id, t.Name, t.Slug, t.AuthorId, t.Description, COUNT(pt.PostId) as PostCount
            FROM Tags t
            LEFT JOIN PostTags pt ON pt.TagId = t.Id
            " + (authorId == Guid.Empty ? "" : "WHERE t.AuthorId = @AuthorId ") + @"
            GROUP BY t.Id, t.Name, t.Slug, t.AuthorId, t.Description
            ORDER BY t.Name";
        return (await conn.QueryAsync<Tag>(sql, new { AuthorId = authorId })).ToList();
    }

    /// <summary>
    /// Tags carrying at least one PUBLISHED post, with that published count. Backs the public
    /// filter chips and any other reader-facing tag list. <see cref="GetAllAsync"/> is the admin
    /// view: it keeps zero-post tags and counts drafts, so using it publicly links readers — and
    /// crawlers — to archives that render empty.
    /// </summary>
    public Task<List<Tag>> GetPublicAsync(Guid authorId) => Memo(authorId, true, () => GetPublicAsyncUncached(authorId));

    private async Task<List<Tag>> GetPublicAsyncUncached(Guid authorId)
    {
        using var conn = _ctx.CreateConnection();
        var sql = @"
            SELECT t.Id, t.Name, t.Slug, t.AuthorId, t.Description, COUNT(p.Id) as PostCount
            FROM Tags t
            INNER JOIN PostTags pt ON pt.TagId = t.Id
            INNER JOIN Posts p ON p.Id = pt.PostId AND p.Status = 'Published' AND (p.Visibility IS NULL OR p.Visibility <> 'unlisted')
            " + (authorId == Guid.Empty ? "" : "WHERE t.AuthorId = @AuthorId ") + @"
            GROUP BY t.Id, t.Name, t.Slug, t.AuthorId, t.Description
            ORDER BY t.Name";
        return (await conn.QueryAsync<Tag>(sql, new { AuthorId = authorId })).ToList();
    }

    public async Task<Tag?> GetByIdAsync(Guid id, Guid authorId)
    {
        using var conn = _ctx.CreateConnection();
        return await conn.QueryFirstOrDefaultAsync<Tag>(
            "SELECT * FROM Tags WHERE Id = @Id AND AuthorId = @AuthorId", new { Id = id, AuthorId = authorId });
    }

    public async Task<Tag?> GetBySlugAsync(string slug, Guid authorId)
    {
        using var conn = _ctx.CreateConnection();
        return await conn.QueryFirstOrDefaultAsync<Tag>(
            "SELECT * FROM Tags WHERE Slug = @Slug AND AuthorId = @AuthorId", new { Slug = slug, AuthorId = authorId });
    }

    public async Task<Tag> GetOrCreateAsync(string name, Guid authorId)
    {
        Changed();
        using var conn = _ctx.CreateConnection();
        var slug = SlugHelper.Generate(name);
        var existing = await conn.QueryFirstOrDefaultAsync<Tag>(
            // By name as well as slug: a tag given a suffixed slug (below) is still found by the name typed next time.
            @"SELECT TOP 1 * FROM Tags WHERE AuthorId = @AuthorId AND (Slug = @Slug OR Name = @Name)
              ORDER BY CASE WHEN Slug = @Slug THEN 0 ELSE 1 END",
            new { Slug = slug, Name = name, AuthorId = authorId });
        if (existing != null) return existing;

        // Slugs are unique across the whole Tags table, not per owner. When another account already holds
        // this slug (a cloud tenant, or a self-hosted row not yet adopted), take the next free "-2", "-3"...
        // instead of failing the INSERT and losing the post's tags with a 500.
        var taken = (await conn.QueryAsync<string>(
            @"SELECT Slug FROM Tags WHERE Slug = @Slug OR Slug LIKE @Prefix ESCAPE '\'",
            new { Slug = slug, Prefix = slug.Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_").Replace("[", @"\[") + "-%" }))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (taken.Contains(slug))
        {
            var n = 2;
            while (taken.Contains($"{slug}-{n}")) n++;
            slug = $"{slug}-{n}";
        }

        var id = Guid.NewGuid();
        await conn.ExecuteAsync(@"
            INSERT INTO Tags (Id, Name, Slug, AuthorId) VALUES (@Id, @Name, @Slug, @AuthorId)",
            new { Id = id, Name = name, Slug = slug, AuthorId = authorId });
        return new Tag { Id = id, Name = name, Slug = slug, AuthorId = authorId };
    }

    public async Task<Guid> CreateAsync(Tag tag)
    {
        Changed();
        using var conn = _ctx.CreateConnection();
        if (tag.Id == Guid.Empty) tag.Id = Guid.NewGuid();
        return await conn.ExecuteScalarAsync<Guid>(@"
            INSERT INTO Tags (Id, Name, Slug, AuthorId)
            OUTPUT INSERTED.Id
            VALUES (@Id, @Name, @Slug, @AuthorId)",
            new { tag.Id, tag.Name, tag.Slug, tag.AuthorId });
    }

    public async Task SetDescriptionAsync(Guid id, Guid authorId, string? description)
    {
        Changed();
        using var conn = _ctx.CreateConnection();
        await conn.ExecuteAsync("UPDATE Tags SET Description = @description WHERE Id = @id AND AuthorId = @authorId", new { id, authorId, description });
    }

    public async Task DeleteAsync(Guid id, Guid authorId)
    {
        Changed();
        using var conn = _ctx.CreateConnection();
        await conn.ExecuteAsync("DELETE FROM Tags WHERE Id = @Id AND AuthorId = @AuthorId", new { Id = id, AuthorId = authorId });
    }

    public async Task<List<Tag>> GetForPostAsync(Guid postId)
    {
        using var conn = _ctx.CreateConnection();
        return (await conn.QueryAsync<Tag>(@"
            SELECT t.* FROM Tags t
            INNER JOIN PostTags pt ON pt.TagId = t.Id
            WHERE pt.PostId = @PostId", new { PostId = postId })).ToList();
    }
}

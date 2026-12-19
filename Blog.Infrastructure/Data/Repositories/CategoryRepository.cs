using Blog.Core.Domain;
using Blog.Core.Interfaces;
using Dapper;

namespace Blog.Infrastructure.Data.Repositories;

public class CategoryRepository : ICategoryRepository
{
    private readonly DapperContext _ctx;
    public CategoryRepository(DapperContext ctx) => _ctx = ctx;

    // Per-request memo. Repositories are registered per request (scoped), so this never outlives one request or crosses
    // users. A public page asked for the categories more than once several times (the controller, the layout, the navbar and the footer
    // each did); now the first asks the database and the rest reuse it. Any write through this repository clears it.
    // Each caller gets its own list, so adding to or removing from it changes nothing for the next.
    private readonly Dictionary<(Guid, bool), List<Category>> _lists = new();
    private void Changed() => _lists.Clear();

    private async Task<List<Category>> Memo(Guid authorId, bool publicOnly, Func<Task<List<Category>>> load)
    {
        if (!_lists.TryGetValue((authorId, publicOnly), out var list)) _lists[(authorId, publicOnly)] = list = await load();
        return new List<Category>(list);
    }

    public Task<List<Category>> GetAllAsync(Guid authorId) => Memo(authorId, false, () => GetAllAsyncUncached(authorId));

    private async Task<List<Category>> GetAllAsyncUncached(Guid authorId)
    {
        using var conn = _ctx.CreateConnection();
        var sql = @"
            SELECT c.Id, c.Name, c.Slug, c.AuthorId, c.ParentId, c.Description, COUNT(p.Id) as PostCount
            FROM Categories c
            LEFT JOIN PostCategories pc ON pc.CategoryId = c.Id
            LEFT JOIN Posts p ON p.Id = pc.PostId AND p.Status = 'Published' AND (p.Visibility IS NULL OR p.Visibility <> 'unlisted')
            " + (authorId == Guid.Empty ? "" : "WHERE c.AuthorId = @AuthorId ") + @"
            GROUP BY c.Id, c.Name, c.Slug, c.AuthorId, c.ParentId, c.Description
            ORDER BY c.Name";
        return (await conn.QueryAsync<Category>(sql, new { AuthorId = authorId })).ToList();
    }

    /// <summary>
    /// Categories carrying at least one PUBLISHED post, with that published count. Reader-facing
    /// counterpart to <see cref="GetAllAsync"/>, which keeps empty categories and counts drafts.
    /// </summary>
    public Task<List<Category>> GetPublicAsync(Guid authorId) => Memo(authorId, true, () => GetPublicAsyncUncached(authorId));

    private async Task<List<Category>> GetPublicAsyncUncached(Guid authorId)
    {
        using var conn = _ctx.CreateConnection();
        var sql = @"
            SELECT c.Id, c.Name, c.Slug, c.AuthorId, c.ParentId, c.Description, COUNT(p.Id) as PostCount
            FROM Categories c
            INNER JOIN PostCategories pc ON pc.CategoryId = c.Id
            INNER JOIN Posts p ON p.Id = pc.PostId AND p.Status = 'Published' AND (p.Visibility IS NULL OR p.Visibility <> 'unlisted')
            " + (authorId == Guid.Empty ? "" : "WHERE c.AuthorId = @AuthorId ") + @"
            GROUP BY c.Id, c.Name, c.Slug, c.AuthorId, c.ParentId, c.Description
            ORDER BY c.Name";
        return (await conn.QueryAsync<Category>(sql, new { AuthorId = authorId })).ToList();
    }

    public async Task<Category?> GetByIdAsync(Guid id, Guid authorId)
    {
        using var conn = _ctx.CreateConnection();
        return await conn.QueryFirstOrDefaultAsync<Category>(
            "SELECT * FROM Categories WHERE Id = @Id AND AuthorId = @AuthorId", new { Id = id, AuthorId = authorId });
    }

    public async Task<Category?> GetBySlugAsync(string slug, Guid authorId)
    {
        using var conn = _ctx.CreateConnection();
        return await conn.QueryFirstOrDefaultAsync<Category>(
            "SELECT * FROM Categories WHERE Slug = @Slug AND AuthorId = @AuthorId", new { Slug = slug, AuthorId = authorId });
    }

    public async Task<Guid> CreateAsync(Category category)
    {
        Changed();
        using var conn = _ctx.CreateConnection();
        if (category.Id == Guid.Empty) category.Id = Guid.NewGuid();
        return await conn.ExecuteScalarAsync<Guid>(@"
            INSERT INTO Categories (Id, Name, Slug, AuthorId, ParentId)
            OUTPUT INSERTED.Id
            VALUES (@Id, @Name, @Slug, @AuthorId, @ParentId)",
            new { category.Id, category.Name, category.Slug, category.AuthorId, category.ParentId });
    }

    public async Task UpdateAsync(Category category)
    {
        Changed();
        using var conn = _ctx.CreateConnection();
        await conn.ExecuteAsync(
            "UPDATE Categories SET Name=@Name, Slug=@Slug WHERE Id=@Id AND AuthorId=@AuthorId",
            new { category.Name, category.Slug, category.Id, category.AuthorId });
    }

    public async Task SetParentAsync(Guid id, Guid authorId, Guid? parentId)
    {
        Changed();
        using var conn = _ctx.CreateConnection();
        await conn.ExecuteAsync("UPDATE Categories SET ParentId = @parentId WHERE Id = @id AND AuthorId = @authorId", new { id, authorId, parentId });
    }

    public async Task SetDescriptionAsync(Guid id, Guid authorId, string? description)
    {
        Changed();
        using var conn = _ctx.CreateConnection();
        await conn.ExecuteAsync("UPDATE Categories SET Description = @description WHERE Id = @id AND AuthorId = @authorId", new { id, authorId, description });
    }

    public async Task DeleteAsync(Guid id, Guid authorId)
    {
        Changed();
        using var conn = _ctx.CreateConnection();
        // The categories beneath it move up to where it was, so none is left pointing at a category that is gone.
        await conn.ExecuteAsync(@"
            UPDATE child SET child.ParentId = gone.ParentId
            FROM Categories child INNER JOIN Categories gone ON gone.Id = child.ParentId
            WHERE gone.Id = @Id AND gone.AuthorId = @AuthorId;
            DELETE FROM Categories WHERE Id = @Id AND AuthorId = @AuthorId;", new { Id = id, AuthorId = authorId });
    }

    public async Task<bool> SlugExistsAsync(string slug, Guid authorId, Guid? excludeId = null)
    {
        using var conn = _ctx.CreateConnection();
        var sql = excludeId.HasValue
            ? "SELECT COUNT(1) FROM Categories WHERE Slug = @Slug AND AuthorId = @AuthorId AND Id != @ExcludeId"
            : "SELECT COUNT(1) FROM Categories WHERE Slug = @Slug AND AuthorId = @AuthorId";
        return await conn.ExecuteScalarAsync<int>(sql, new { Slug = slug, AuthorId = authorId, ExcludeId = excludeId }) > 0;
    }

    public async Task<List<Category>> GetForPostAsync(Guid postId)
    {
        using var conn = _ctx.CreateConnection();
        return (await conn.QueryAsync<Category>(@"
            SELECT c.* FROM Categories c
            INNER JOIN PostCategories pc ON pc.CategoryId = c.Id
            WHERE pc.PostId = @PostId", new { PostId = postId })).ToList();
    }
}

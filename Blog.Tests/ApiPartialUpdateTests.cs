using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Blog.Core.Interfaces;
using Blog.Web.Services;
using Dapper;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Blog.Tests;

/// <summary>
/// <c>PUT /api/v1/posts/{id}</c> changes only what it is sent. A script that sent a new title alone used to
/// remove every category and tag from the post (an omitted list was read as an empty one), which took the post
/// off its archives without a word. Leaving a list out keeps it; sending an empty list still clears it.
/// </summary>
public class ApiPartialUpdateTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;
    public ApiPartialUpdateTests(WebApplicationFactory<Program> factory) => _factory = factory;

    private static StringContent Body(object o) => new(JsonSerializer.Serialize(o), Encoding.UTF8, "application/json");

    [Fact]
    public async Task An_update_without_categories_or_tags_keeps_them_and_empty_lists_clear_them()
    {
        if (!TestDatabase.Available(_factory) || !TestDatabase.ApiConfigured(_factory.Services)) return;   // no database or no Jwt:Key: skip
        using var scope = _factory.Services.CreateScope();
        var admin = await scope.ServiceProvider.GetRequiredService<IUserRepository>().GetFirstAdminAsync();
        if (admin is null) return;
        var owner = await scope.ServiceProvider.GetRequiredService<SiteScope>().TaxonomyOwnerAsync(admin.Id);
        var cs = _factory.Services.GetRequiredService<IConfiguration>().GetConnectionString("DefaultConnection");
        await using var conn = new SqlConnection(cs);

        var tag = Guid.NewGuid().ToString("N")[..8];
        var userId = Guid.NewGuid();
        var postId = Guid.NewGuid();
        var categoryId = Guid.NewGuid();
        var tagId = Guid.NewGuid();
        var email = $"zz-api-partial-{tag}@example.invalid";
        try
        {
            await conn.ExecuteAsync(@"
                INSERT INTO Users (Id, Email, Username, DisplayName, PasswordHash, Role, IsActive, UpdatedAt)
                VALUES (@userId, @email, @email, N'API partial update check', N'x', 'Author', 1, SYSUTCDATETIME());
                INSERT INTO RolesUsers (RoleId, UserId) SELECT Id, @userId FROM Roles WHERE Name = 'Author';
                INSERT INTO Categories (Id, Name, Slug, AuthorId) VALUES (@categoryId, @catName, @catSlug, @owner);
                INSERT INTO Tags (Id, Name, Slug, AuthorId) VALUES (@tagId, @tagName, @tagSlug, @owner);
                INSERT INTO Posts (Id, Title, Slug, Html, Plaintext, Status, Visibility, Type, AuthorId, CreatedAt, UpdatedAt)
                VALUES (@postId, N'zz partial update', @slug, N'<p>Body</p>', N'Body', N'Draft', N'public', N'post', @userId, SYSUTCDATETIME(), SYSUTCDATETIME());
                INSERT INTO PostCategories (PostId, CategoryId) VALUES (@postId, @categoryId);
                INSERT INTO PostTags (PostId, TagId) VALUES (@postId, @tagId);",
                new { userId, email, categoryId, catName = "zz partial cat " + tag, catSlug = "zz-partial-cat-" + tag, owner,
                      tagId, tagName = "zz partial tag " + tag, tagSlug = "zz-partial-tag-" + tag, postId, slug = "zz-partial-" + tag });

            var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TestApiTokens.For(_factory.Services, userId));
            Task<int> Count(string table) => conn.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM {table} WHERE PostId = @postId", new { postId });

            // A new title alone: the title changes, the category and tag stay.
            var put = await client.PutAsync($"/api/v1/posts/{postId}", Body(new { title = "zz partial update renamed" }));
            Assert.Equal(HttpStatusCode.OK, put.StatusCode);
            Assert.Equal("zz partial update renamed", await conn.ExecuteScalarAsync<string>("SELECT Title FROM Posts WHERE Id = @postId", new { postId }));
            Assert.Equal(1, await Count("PostCategories"));
            Assert.Equal(1, await Count("PostTags"));

            // An id that is not one of the site's categories is refused before anything is written (E2E 2026-12-14:
            // it used to remove the post's categories, then fail on the foreign key with a 500).
            put = await client.PutAsync($"/api/v1/posts/{postId}", Body(new { title = "zz must not be saved", categoryIds = new[] { Guid.NewGuid() } }));
            Assert.Equal(HttpStatusCode.BadRequest, put.StatusCode);
            Assert.Contains("categories", await put.Content.ReadAsStringAsync());
            Assert.Equal(1, await Count("PostCategories"));
            Assert.Equal("zz partial update renamed", await conn.ExecuteScalarAsync<string>("SELECT Title FROM Posts WHERE Id = @postId", new { postId }));

            // Empty lists are a deliberate "none": both are cleared.
            put = await client.PutAsync($"/api/v1/posts/{postId}", Body(new { categoryIds = Array.Empty<Guid>(), tags = Array.Empty<string>() }));
            Assert.Equal(HttpStatusCode.OK, put.StatusCode);
            Assert.Equal(0, await Count("PostCategories"));
            Assert.Equal(0, await Count("PostTags"));
        }
        finally
        {
            await conn.ExecuteAsync(@"DELETE FROM Posts WHERE Id = @postId; DELETE FROM Categories WHERE Id = @categoryId; DELETE FROM Tags WHERE Id = @tagId;
                                      DELETE FROM AuditLogs WHERE UserId = @userId; DELETE FROM Revisions WHERE EntityId = @postId;
                                      DELETE FROM RolesUsers WHERE UserId = @userId; DELETE FROM Users WHERE Id = @userId;",
                new { postId, categoryId, tagId, userId });
        }
    }
}

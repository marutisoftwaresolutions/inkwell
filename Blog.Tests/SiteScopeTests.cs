using System.Text.RegularExpressions;
using Blog.Core.Interfaces;
using Dapper;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Blog.Core.Services;
using Blog.Infrastructure.Data;
using Xunit;

namespace Blog.Tests;

/// <summary>
/// A self-hosted site is one site with several writers (E2E + VAPT pass 2026-12-13, finding 3): public listings
/// show every author's published posts, and categories, tags and series are one shared set owned by the site owner.
/// Cloud mode keeps one site per account.
/// </summary>
public class SiteScopeTests
{
    private static readonly Guid Owner = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Writer = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private static string Root()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "Blog.slnx"))) dir = Path.GetDirectoryName(dir);
        return dir ?? throw new InvalidOperationException("repository root not found");
    }

    private static string Read(params string[] parts) => File.ReadAllText(Path.Combine([Root(), .. parts]));

    // ── The rules ──────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Self_hosted_listings_show_every_author()
    {
        Assert.Null(SiteScopeRules.ListingAuthor(cloudMode: false, Owner));
        Assert.Null(SiteScopeRules.ListingAuthor(cloudMode: false, Guid.Empty));
    }

    [Fact]
    public void Cloud_listings_show_only_the_tenant_and_an_unresolved_tenant_is_not_narrowed()
    {
        Assert.Equal(Owner, SiteScopeRules.ListingAuthor(cloudMode: true, Owner));
        Assert.Null(SiteScopeRules.ListingAuthor(cloudMode: true, Guid.Empty));
    }

    [Fact]
    public void Self_hosted_writers_share_the_site_owners_taxonomy()
    {
        Assert.Equal(Owner, SiteScopeRules.TaxonomyOwner(cloudMode: false, Writer, Owner));
        Assert.Equal(Owner, SiteScopeRules.TaxonomyOwner(cloudMode: false, Owner, Owner));
    }

    [Fact]
    public void Cloud_accounts_keep_their_own_taxonomy_and_a_site_without_an_admin_falls_back_to_the_writer()
    {
        Assert.Equal(Writer, SiteScopeRules.TaxonomyOwner(cloudMode: true, Writer, Owner));
        Assert.Equal(Writer, SiteScopeRules.TaxonomyOwner(cloudMode: false, Writer, null));
        Assert.Equal(Writer, SiteScopeRules.TaxonomyOwner(cloudMode: false, Writer, Guid.Empty));
    }

    // ── Who manages the shared set ─────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(false, true, true)]    // self-hosted Admin or Editor
    [InlineData(false, false, false)]  // self-hosted Author: tags their own posts, does not manage the site's set
    [InlineData(true, false, true)]    // cloud: the account's own set, permission alone decides
    public void Only_site_editors_manage_a_self_hosted_sites_shared_taxonomy(bool cloud, bool adminOrEditor, bool expected) =>
        Assert.Equal(expected, SiteScopeRules.MayManageSharedTaxonomy(cloud, adminOrEditor));

    private static System.Security.Claims.ClaimsPrincipal Person(string role, params string[] permissions)
    {
        var claims = new List<System.Security.Claims.Claim> { new(System.Security.Claims.ClaimTypes.Role, role) };
        claims.AddRange(permissions.Select(p => new System.Security.Claims.Claim("Permission", p)));
        return new(new System.Security.Claims.ClaimsIdentity(claims, "test"));
    }

    [Fact]
    public void Sidebar_offers_categories_tags_and_series_only_to_those_who_may_manage_them()
    {
        static string[] Labels(System.Security.Claims.ClaimsPrincipal u, bool cloud) =>
            Blog.Web.Models.DeskNavigation.Visible(u, cloud).Select(i => i.Label).ToArray();
        var author = Person("Author", "posts.edit", "categories.manage", "tags.manage");
        var editor = Person("Editor", "posts.edit", "categories.manage", "tags.manage");
        var contributor = Person("Contributor", "posts.edit");

        foreach (var label in new[] { "Categories", "Tags", "Series" })
        {
            Assert.DoesNotContain(label, Labels(author, cloud: false));
            Assert.Contains(label, Labels(editor, cloud: false));
            Assert.Contains(label, Labels(author, cloud: true));
            Assert.DoesNotContain(label, Labels(contributor, cloud: true));   // no permission, no link
        }
    }

    [Fact]
    public void Category_and_tag_policies_apply_the_shared_set_rule_and_the_editor_hides_its_manage_links()
    {
        var program = Read("Blog.Web", "Program.cs");
        foreach (var policy in new[] { "\"CanManageCategories\"", "\"CanManageTags\"" })
        {
            var at = program.IndexOf("options.AddPolicy(" + policy, StringComparison.Ordinal);
            Assert.True(at > 0);
            Assert.Contains("SiteScopeRules.MayManageSharedTaxonomy(sharedTaxonomyCloud", program.Substring(at, 400));
        }
        foreach (var view in new[] { "Create.cshtml", "Edit.cshtml" })
        {
            var src = Read("Blog.Web", "Views", "Posts", view);
            Assert.Equal(2, Regex.Matches(src, @"@if \(manageTaxonomy\)\s*\{\s*<div class=""p-2 border-t border-border bg-muted/30"">\s*<a href=""/admin/(categories|tags)""").Count);
        }
    }

    // ── The reader surface uses the rule everywhere it lists posts ─────────────────────────────────────

    [Fact]
    public void Reader_listings_never_filter_by_the_first_admin_directly()
    {
        var blog = Read("Blog.Web", "Controllers", "BlogController.cs");
        Assert.DoesNotContain("AuthorId = ownerId == Guid.Empty ? null : ownerId", blog);
        Assert.DoesNotContain("ownerId == Guid.Empty ? (Guid?)null : ownerId", blog);
        Assert.DoesNotContain("GetMostReadAsync(4, ownerId == Guid.Empty ? null : ownerId)", blog);
        // home, category, tag, feed, popular, three sitemap paths and llms-full.txt
        Assert.True(Regex.Matches(blog, @"SiteScopeRules\.ListingAuthor\(_tenantContext\.IsCloudMode, ownerId\)").Count >= 9);

        var error = Read("Blog.Web", "Controllers", "ErrorController.cs");
        Assert.Contains("SiteScopeRules.ListingAuthor(_tenantContext.IsCloudMode, userId)", error);
    }

    // ── The Desk files and offers taxonomy through the site owner ──────────────────────────────────────

    [Theory]
    [InlineData("CategoriesController.cs", "_categories.")]
    [InlineData("TagsController.cs", "_tags.")]
    public void Category_and_tag_screens_work_on_the_shared_set(string file, string repo)
    {
        var src = Read("Blog.Web", "Controllers", file);
        Assert.Contains("TaxonomyOwnerAsync(", src);
        Assert.DoesNotContain("var userId = Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);", src);
        Assert.Contains(repo, src);
    }

    [Fact]
    public void Series_screen_works_on_the_shared_set_and_offers_every_writers_posts()
    {
        var src = Read("Blog.Web", "Controllers", "SeriesController.cs");
        Assert.DoesNotContain("CurrentUserId()", src);
        Assert.Contains("Scope.TaxonomyOwnerAsync(", src);
        Assert.Contains("AuthorId = Scope.ListingAuthor(userId)", src);
    }

    [Fact]
    public void Post_editor_and_api_file_tags_under_the_site_owner()
    {
        var posts = Read("Blog.Web", "Controllers", "PostsController.cs");
        Assert.DoesNotContain("_categories.GetAllAsync(userId)", posts);
        Assert.DoesNotContain("_tags.GetAllAsync(userId)", posts);
        Assert.DoesNotContain("_tags.GetOrCreateAsync(tag, userId)", posts);
        Assert.DoesNotMatch(@"_postService\.(Create|Update)PostAsync\([^;]*, userId, ", posts);

        var api = Read("Blog.Web", "Controllers", "Api", "PostsApiController.cs");
        Assert.Equal(2, Regex.Matches(api, @"SiteScope>\(\)\.TaxonomyOwnerAsync\(userId\)").Count);

        var import = Read("Blog.Web", "Services", "Import", "ImportProcessor.cs");
        Assert.Contains("AuthorId = taxonomyOwner, ParentId = parentId", import);
        Assert.Contains("Slug = t.Slug, AuthorId = taxonomyOwner });", import);
    }

    // ── Existing data: adopted at startup on self-hosted sites, same SQL as the dated script ───────────

    [Fact]
    public void Startup_adoption_and_the_dated_script_run_the_same_statement()
    {
        static string Norm(string s) => Regex.Replace(s, @"\s+", " ").Trim();
        var script = Read("DBScripts", "2026-12-13_self-hosted-shared-taxonomy.sql");
        var start = script.IndexOf("-- BEGIN adoption", StringComparison.Ordinal);
        var end = script.IndexOf("-- END adoption", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        var block = script[(script.IndexOf('\n', start) + 1)..end];
        Assert.Equal(Norm(SiteTaxonomyAdoption.Sql), Norm(block));
    }

    [Fact]
    public void Adoption_runs_only_on_self_hosted_sites()
    {
        var program = Read("Blog.Web", "Program.cs");
        var call = program.IndexOf("GetRequiredService<Blog.Infrastructure.Data.SiteTaxonomyAdoption>()", StringComparison.Ordinal);
        Assert.True(call > 0);
        var guard = program.LastIndexOf("if (!string.Equals(app.Configuration[\"DeploymentMode\"], \"Cloud\"", call, StringComparison.Ordinal);
        Assert.True(guard > 0 && call - guard < 400, "the startup adoption must sit inside the self-hosted guard");
    }
}

/// <summary>
/// Tag slugs are unique across the whole table. Creating a tag whose slug another account already holds takes the next
/// free suffix instead of failing the post save with a 500 (found while proving finding 3, 2026-12-13).
/// </summary>
public class TagSlugCollisionTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;
    public TagSlugCollisionTests(WebApplicationFactory<Program> factory) => _factory = factory;

    [Fact]
    public async Task A_slug_held_by_another_account_gets_a_suffix_instead_of_a_unique_key_error()
    {
        if (!TestDatabase.Available(_factory)) return;   // no database on this machine: skip
        var cs = _factory.Services.GetRequiredService<IConfiguration>().GetConnectionString("DefaultConnection");
        await using var conn = new SqlConnection(cs);
        var users = (await conn.QueryAsync<Guid>("SELECT TOP 2 Id FROM Users ORDER BY CreatedAt")).ToList();
        if (users.Count < 2) return;   // needs two accounts to own the two tags
        var (holder, writer) = (users[0], users[1]);
        var name = "zz-collide-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            await conn.ExecuteAsync("INSERT INTO Tags (Id, Name, Slug, AuthorId) VALUES (NEWID(), @name, @name, @holder)", new { name, holder });
            using var scope = _factory.Services.CreateScope();
            var tags = scope.ServiceProvider.GetRequiredService<ITagRepository>();

            var created = await tags.GetOrCreateAsync(name, writer);
            Assert.Equal(name + "-2", created.Slug);
            Assert.Equal(writer, created.AuthorId);

            var again = await tags.GetOrCreateAsync(name, writer);   // the writer's own copy is found on the next call
            Assert.Equal(created.Id, again.Id);
        }
        finally
        {
            await conn.ExecuteAsync("DELETE FROM Tags WHERE Name = @name", new { name });
        }
    }
}

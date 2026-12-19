using System.Text.RegularExpressions;
using Blog.Core.Domain;
using Blog.Core.Interfaces;
using Blog.Core.Services;
using Dapper;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;

namespace Blog.Tests;

/// <summary>
/// Faults from the review of 2026-11-29 fixed on 2026-12-13: words that only fit one site written
/// into views every site shares, "popular posts" that were the newest posts, trashed posts on the
/// dashboard, and empty category archives in the sitemap.
/// </summary>
public class HomeMetaDescriptionTests
{
    [Fact]
    public void A_full_description_is_used_exactly_as_the_site_wrote_it()
    {
        var own = "Notes from a small bakery in Leeds: what we bake each week, how we bake it, and where to find us on market days in the city.";
        Assert.Equal(own, HomeMetaDescription.Build(own, ["Bread", "Markets"]));
    }

    [Theory]
    [InlineData("A weekly letter about gardening", new[] { "Vegetables", "Tools", "Seeds", "Extra" }, "A weekly letter about gardening. Covering Vegetables, Tools and Seeds.")]
    [InlineData("A weekly letter about gardening.", new[] { "Vegetables", "Tools" }, "A weekly letter about gardening. Covering Vegetables and Tools.")]
    [InlineData("Field notes", new[] { "Birds" }, "Field notes. Covering Birds.")]
    [InlineData("Field notes", new string[0], "Field notes")]
    [InlineData("", new[] { "Birds", "Moths" }, "Covering Birds and Moths.")]
    [InlineData(null, new string[0], "")]
    public void A_short_one_is_followed_by_the_sites_own_categories_and_nothing_else(string? description, string[] categories, string expected) =>
        Assert.Equal(expected, HomeMetaDescription.Build(description, categories));

    [Fact]
    public void It_never_says_what_kind_of_site_this_is_and_never_runs_past_a_snippet()
    {
        var built = HomeMetaDescription.Build("Thoughts", ["A very long category name that goes on and on", "Another long category name for good measure", "And a third one, longer still than the others"]);
        Assert.True(built.Length <= HomeMetaDescription.MaxLength + 1, built);   // SmartTruncate may add an ellipsis
        foreach (var word in new[] { "review", "buyer", "comparison", "guide", "hands-on" })
            Assert.DoesNotContain(word, HomeMetaDescription.Build("Thoughts", ["Bread", "Markets", "Ovens"]), StringComparison.OrdinalIgnoreCase);
    }
}

public class CategoryBranchTests
{
    private static readonly Guid Root = Guid.NewGuid(), Child = Guid.NewGuid(), Grandchild = Guid.NewGuid(), Other = Guid.NewGuid();
    private static readonly (Guid, Guid?)[] Tree = [(Root, null), (Child, Root), (Grandchild, Child), (Other, null)];

    [Fact]
    public void A_parent_counts_when_something_beneath_it_does()
    {
        Assert.True(CategoryBranch.HasAny(Root, Tree, new HashSet<Guid> { Grandchild }));
        Assert.True(CategoryBranch.HasAny(Child, Tree, new HashSet<Guid> { Grandchild }));
        Assert.True(CategoryBranch.HasAny(Other, Tree, new HashSet<Guid> { Other }));
        Assert.False(CategoryBranch.HasAny(Other, Tree, new HashSet<Guid> { Grandchild }));
        Assert.False(CategoryBranch.HasAny(Grandchild, Tree, new HashSet<Guid> { Root }));   // a child is not credited with its parent's posts
        Assert.False(CategoryBranch.HasAny(Root, Tree, new HashSet<Guid>()));
    }

    [Fact]
    public void A_loop_in_the_parent_links_ends_instead_of_running_for_ever()
    {
        Guid a = Guid.NewGuid(), b = Guid.NewGuid();
        Assert.False(CategoryBranch.HasAny(a, [(a, b), (b, a)], new HashSet<Guid> { Guid.NewGuid() }));
    }
}

public class TenantNeutralSourceTests
{
    private static readonly string Root = ListingHeadingSourceTests.RepoRoot();

    [Fact]
    public void Views_every_site_shares_do_not_describe_one_kind_of_site()
    {
        // The Verdict layout and the roundup partials exist for comparison sites and are chosen on purpose, so
        // they are the one place these words belong; the landing page is the platform's own advertisement.
        var views = Path.Combine(Root, "Blog.Web", "Views");
        var offenders = new List<string>();
        foreach (var file in Directory.EnumerateFiles(views, "*.cshtml", SearchOption.AllDirectories))
        {
            var name = Path.GetFileName(file);
            if (name.Contains("Verdict") || name.StartsWith("_Roundup_") || file.Contains(Path.DirectorySeparatorChar + "Landing" + Path.DirectorySeparatorChar)) continue;
            var text = Regex.Replace(File.ReadAllText(file), @"@\*[\s\S]*?\*@", "");
            foreach (var phrase in new[] { "reviews and guides", "reviews &amp; guides", "buyer's guides", "buyer&#39;s guides", "hands-on reviews", "Optometry", "optical" })
                if (text.Contains(phrase, StringComparison.OrdinalIgnoreCase)) offenders.Add($"{name}: \"{phrase}\"");
        }
        Assert.True(offenders.Count == 0, "Site-specific wording in shared views: " + string.Join("; ", offenders));

        var index = File.ReadAllText(Path.Combine(views, "Blog", "Index.cshtml"));
        Assert.Contains("HomeMetaDescription.Build(tagline, catNames)", index);
    }

    [Fact]
    public void The_removed_and_failed_pages_each_have_one_heading_and_a_way_on()
    {
        foreach (var name in new[] { "Gone.cshtml", "GenericError.cshtml" })
        {
            var page = File.ReadAllText(Path.Combine(Root, "Blog.Web", "Views", "Error", name));
            Assert.Equal(1, Regex.Matches(page, "<h1[\\s>]").Count);
            Assert.Contains("Go to the home page", page);
            Assert.Contains("/search", page);
            Assert.Contains("aria-hidden=\"true\"", page);   // the picture is decoration
            Assert.DoesNotContain("Oops", page);
            Assert.DoesNotContain("!</", page);
        }
    }

    [Fact]
    public void No_query_names_a_post_status_that_does_not_exist()
    {
        // 'Trash' is not a status ('Trashed' is), so "Status != 'Trash'" excluded nothing and trashed posts were
        // listed under recent posts on the dashboard.
        var statuses = Enum.GetNames<PostStatus>().ToHashSet();
        var bad = new List<string>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(Root, "Blog.Infrastructure", "Data", "Repositories"), "*.cs"))
        {
            var source = File.ReadAllText(file);
            // The post's own status only: "p.Status" or a bare "Status", not a joined table's (a comment is 'Approved').
            foreach (Match m in Regex.Matches(source, @"(?:\bp\.|(?<![\w.]))Status\s*(?:=|<>|!=)\s*'([A-Za-z]+)'"))
                if (Path.GetFileName(file).StartsWith("Post") && !statuses.Contains(m.Groups[1].Value)) bad.Add($"{Path.GetFileName(file)}: {m.Value}");
        }
        Assert.True(bad.Count == 0, "Post status literals that are not statuses: " + string.Join("; ", bad));
    }

    [Fact]
    public void Most_read_lists_ask_for_the_most_read()
    {
        var blog = File.ReadAllText(Path.Combine(Root, "Blog.Web", "Controllers", "BlogController.cs"));
        var error = File.ReadAllText(Path.Combine(Root, "Blog.Web", "Controllers", "ErrorController.cs"));
        Assert.Contains("ViewBag.PopularPosts = await _posts.GetMostReadAsync(4,", blog);
        Assert.Contains("ViewBag.PopularPosts = await _posts.GetMostReadAsync(5,", error);
        Assert.DoesNotContain("OrderByDescending(p => p.ViewCount)", blog);
        Assert.DoesNotContain("OrderByDescending(p => p.ViewCount)", error);
        Assert.Contains("CategoryBranch.HasAny(", blog);   // the sitemap leaves empty category archives out
        Assert.DoesNotContain("per-rule hit-count", File.ReadAllText(Path.Combine(Root, "README.md")));
    }
}

public class MostReadAndRecentTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;
    private readonly ITestOutputHelper _out;

    public MostReadAndRecentTests(WebApplicationFactory<Program> factory, ITestOutputHelper output)
    {
        _factory = factory;
        _out = output;
    }

    [Fact]
    public async Task An_old_post_everybody_reads_outranks_a_new_one_and_only_public_posts_are_listed()
    {
        if (!TestDatabase.Available(_factory)) { _out.WriteLine("Database unavailable; skipping."); return; }
        var cs = _factory.Services.GetRequiredService<IConfiguration>().GetConnectionString("DefaultConnection")!;
        using var scope = _factory.Services.CreateScope();
        var posts = scope.ServiceProvider.GetRequiredService<IPostRepository>();
        var admin = await scope.ServiceProvider.GetRequiredService<IUserRepository>().GetFirstAdminAsync();
        if (admin is null) { _out.WriteLine("No admin in this database; skipping."); return; }

        await using var conn = new SqlConnection(cs);
        var top = await conn.ExecuteScalarAsync<int?>("SELECT MAX(ViewCount) FROM Posts") ?? 0;
        var tag = Guid.NewGuid().ToString("N")[..8];
        async Task<Guid> Make(string name, PostStatus status, int daysAgo, int views, string? visibility = null)
        {
            var id = await posts.CreateAsync(new Post { Title = $"zz most-read {name} {tag}", Slug = $"zz-most-read-{name}-{tag}", Html = "<p>x</p>", Plaintext = "x", AuthorId = admin.Id, Status = status, PublishedAt = DateTime.UtcNow.AddDays(-daysAgo) });
            await conn.ExecuteAsync("UPDATE Posts SET ViewCount = @views, Visibility = @visibility, PublishedAt = @at WHERE Id = @id", new { views, visibility, at = DateTime.UtcNow.AddDays(-daysAgo), id });
            return id;
        }
        var ids = new List<Guid>();
        try
        {
            var oldFavourite = await Make("old", PostStatus.Published, 400, top + 1000); ids.Add(oldFavourite);
            var fresh = await Make("new", PostStatus.Published, 0, top + 10); ids.Add(fresh);
            var unlisted = await Make("unlisted", PostStatus.Published, 5, top + 5000, "unlisted"); ids.Add(unlisted);
            var draft = await Make("draft", PostStatus.Draft, 5, top + 6000); ids.Add(draft);
            var trashed = await Make("trashed", PostStatus.Trashed, 5, top + 7000); ids.Add(trashed);

            var mostRead = await posts.GetMostReadAsync(4);
            Assert.Equal(oldFavourite, mostRead[0].Id);   // the newest-four approach could never show a 400-day-old post
            Assert.Equal(fresh, mostRead[1].Id);
            Assert.DoesNotContain(mostRead, p => p.Id == unlisted || p.Id == draft || p.Id == trashed);
            Assert.False(string.IsNullOrEmpty(mostRead[0].Title));
            Assert.False(string.IsNullOrEmpty(mostRead[0].Slug));
            Assert.True(string.IsNullOrEmpty(mostRead[0].Html), "A short list must not load article bodies.");

            // Recent posts on the dashboard: a trashed post is not one of them; a draft still is.
            var recent = await posts.GetRecentPostsAsync(200);
            Assert.DoesNotContain(recent, p => p.Id == trashed);
            Assert.Contains(recent, p => p.Id == draft);
        }
        finally
        {
            await conn.ExecuteAsync("DELETE FROM Revisions WHERE EntityId IN @ids; DELETE FROM Posts WHERE Id IN @ids;", new { ids });
        }
    }

    [Fact]
    public async Task The_home_page_and_the_removed_page_say_nothing_site_specific()
    {
        if (!TestDatabase.Available(_factory)) { _out.WriteLine("Database unavailable; skipping."); return; }
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var home = await client.GetStringAsync("/");
        var description = System.Net.WebUtility.HtmlDecode(Regex.Match(home, "<meta name=\"description\" content=\"([^\"]*)\"").Groups[1].Value);
        _out.WriteLine("home description: " + description);
        Assert.False(string.IsNullOrWhiteSpace(description));
        Assert.DoesNotContain("buyer's guides", description, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("hands-on reviews", description, StringComparison.OrdinalIgnoreCase);

        var gone = await client.GetAsync("/error/410");
        var html = await gone.Content.ReadAsStringAsync();
        Assert.Contains("This page is no longer available", html);
        Assert.Contains("Go to the home page", html);
        Assert.DoesNotContain("reviews", Regex.Match(html, "<main[\\s\\S]*?</main>").Value is { Length: > 0 } main ? Regex.Match(main, "This page is no longer available[\\s\\S]{0,900}").Value : "");
    }
}

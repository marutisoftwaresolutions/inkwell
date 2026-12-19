using System.Text.RegularExpressions;
using Blog.Core.Interfaces;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;

namespace Blog.Tests;

/// <summary>
/// Every listing page carries exactly one h1. Until 2026-11-15 category and tag archives had none in any layout, the
/// home page had none in thirteen of the twenty layouts, and search results had two in four of them.
/// </summary>
public class ListingHeadingSourceTests
{
    private static readonly string[] HeroLayouts = { "Broadsheet", "Classic", "Modern", "Neutral", "Showcase", "Studio" };

    [Fact]
    public void A_layout_never_prints_a_fixed_h1_of_its_own_except_the_magazine_masthead()
    {
        var views = Path.Combine(RepoRoot(), "Blog.Web", "Views", "Blog");
        foreach (var file in Directory.EnumerateFiles(views, "_Index_*.cshtml"))
        {
            var count = Regex.Matches(File.ReadAllText(file), "<h1[\\s>]").Count;
            var allowed = Path.GetFileName(file) == "_Index_Magazine.cshtml" ? 1 : 0;   // the home masthead, first page only
            Assert.True(count == allowed, $"{Path.GetFileName(file)} has {count} literal h1 element(s); expected {allowed}");
        }
    }

    [Fact]
    public void A_hero_title_steps_down_when_the_page_has_its_own_heading()
    {
        var views = Path.Combine(RepoRoot(), "Blog.Web", "Views", "Blog");
        foreach (var name in HeroLayouts)
        {
            var source = File.ReadAllText(Path.Combine(views, $"_Index_{name}.cshtml"));
            Assert.Contains("var heroHeading = (ViewData[\"PageHasHeading\"] as bool? ?? false) ? \"h2\" : \"h1\";", source);
            Assert.Contains("@Html.Raw(\"</\" + heroHeading + \">\")", source);
        }
    }

    [Fact]
    public void The_listing_view_gives_archives_search_and_the_home_page_their_heading()
    {
        var index = File.ReadAllText(Path.Combine(RepoRoot(), "Blog.Web", "Views", "Blog", "Index.cshtml"));
        Assert.Contains("<h1>@archiveHeading</h1>", index);
        Assert.Contains("<h1 class=\"ink-visually-hidden\">", index);
        Assert.Contains("ViewData[\"PageHasHeading\"] = true;", index);
        // Only Magazine draws the home heading itself (its masthead tagline). A hero layout must not be listed: its
        // hero is the newest post, and a post title as the home page's h1 changes with every post (2026-11-21).
        var homeHeadingLine = index.Split('\n').Single(l => l.Contains("var layoutsWithHomeHeading"));
        Assert.Contains("\"Magazine\"", homeHeadingLine);
        foreach (var name in HeroLayouts) Assert.DoesNotContain($"\"{name}\"", homeHeadingLine);
        Assert.Contains("homeHeadingTagline", index);

        var controller = File.ReadAllText(Path.Combine(RepoRoot(), "Blog.Web", "Controllers", "BlogController.cs"));
        Assert.Contains("ViewBag.ArchiveKind = \"Category\"; ViewBag.ArchiveHeading = categoryName;", controller);
        Assert.Contains("ViewBag.ArchiveKind = \"Tag\"; ViewBag.ArchiveHeading = tagName;", controller);

        var css = File.ReadAllText(Path.Combine(RepoRoot(), "Blog.Web", "wwwroot", "css", "inkwell.css"));
        Assert.Contains(".ink-visually-hidden {", css);
    }

    internal static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Blog.slnx"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }
}

/// <summary>The same rule on rendered pages, with whatever layout the dev site uses. Skips without a database.</summary>
public class ListingHeadingRenderTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;
    private readonly ITestOutputHelper _out;

    public ListingHeadingRenderTests(WebApplicationFactory<Program> factory, ITestOutputHelper output)
    {
        _factory = factory;
        _out = output;
    }

    [Fact]
    public async Task Home_search_category_and_tag_pages_each_have_one_h1()
    {
        if (!TestDatabase.Available(_factory)) { _out.WriteLine("Dev database unavailable; skipping."); return; }

        using var scope = _factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<IUserRepository>();
        var ownerId = (await users.GetFirstAdminAsync())?.Id ?? Guid.Empty;
        var category = (await scope.ServiceProvider.GetRequiredService<ICategoryRepository>().GetPublicAsync(ownerId)).FirstOrDefault();

        var paths = new List<string> { "/", "/search?q=software" };
        if (category is not null) paths.Add("/category/" + category.Slug);

        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var home = await client.GetStringAsync("/");
        var tag = Regex.Match(home, "href=\"(/tag/[a-z0-9-]+)\"");
        if (tag.Success) paths.Add(tag.Groups[1].Value);

        foreach (var path in paths)
        {
            var response = await client.GetAsync(path);
            if (!response.IsSuccessStatusCode) { _out.WriteLine($"{path}: {(int)response.StatusCode}; skipped."); continue; }
            var html = await response.Content.ReadAsStringAsync();
            var count = Regex.Matches(html, "<h1[\\s>]").Count;
            Assert.True(count == 1, $"{path} has {count} h1 element(s)");
        }

        // The home page's h1 names the site, whatever the layout; it is never the lead post's title.
        var settings = await scope.ServiceProvider.GetRequiredService<ISettingRepository>().GetSettingsAsync(ownerId);
        var homeH1 = Regex.Match(home, "<h1[^>]*>(.*?)</h1>", RegexOptions.Singleline);
        if (homeH1.Success && !string.IsNullOrWhiteSpace(settings.SiteName) && !home.Contains("ink-masthead"))
        {
            var text = System.Net.WebUtility.HtmlDecode(Regex.Replace(homeH1.Groups[1].Value, "<[^>]+>", "")).Trim();
            Assert.StartsWith(settings.SiteName.Trim(), text);
        }

        if (category is not null)
        {
            var html = await client.GetStringAsync("/category/" + category.Slug);
            Assert.Contains("ink-archive-head", html);
            Assert.Matches("<h1>\\s*" + Regex.Escape(System.Net.WebUtility.HtmlEncode(category.Name)) + "\\s*</h1>", html);
        }
    }
}

/// <summary>
/// One h1 on the home, search, category and tag pages in every one of the layouts the theme screen
/// offers, on rendered pages. The render test above only sees the layout the connected site happens to
/// use, so nineteen layouts were covered by a source scan alone. This builds a scratch site from
/// init.sql and the sample content, switches it through each layout the way the theme screen does, and
/// counts. Skips without a database or the right to create one.
/// </summary>
public class ListingHeadingEveryLayoutTests
{
    private const string ScratchDb = "blog_layouttest";
    private readonly ITestOutputHelper _out;
    public ListingHeadingEveryLayoutTests(ITestOutputHelper output) => _out = output;

    internal static IReadOnlyList<string> Layouts()
    {
        var controller = File.ReadAllText(Path.Combine(ListingHeadingSourceTests.RepoRoot(), "Blog.Web", "Controllers", "ThemeSettingsController.cs"));
        var start = controller.IndexOf("var validLayouts = new[] {", StringComparison.Ordinal);
        var list = controller[start..controller.IndexOf("};", start, StringComparison.Ordinal)];
        return Regex.Matches(list, "\"([A-Za-z]+)\"").Select(m => m.Groups[1].Value).ToList();
    }

    [Fact]
    public async Task Home_search_category_and_tag_pages_have_one_h1_in_every_layout()
    {
        var layouts = Layouts();
        Assert.Equal(20, layouts.Count);

        using var probe = new WebApplicationFactory<Program>();
        if (!TestDatabase.Available(probe)) { _out.WriteLine("Database unavailable; skipping."); return; }
        var cs = probe.Services.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>()["ConnectionStrings:DefaultConnection"]!;
        var master = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(cs) { InitialCatalog = "master" }.ConnectionString;
        var scratch = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(cs) { InitialCatalog = ScratchDb }.ConnectionString;

        async Task RunAsync(string connectionString, string sql)
        {
            await using var c = new Microsoft.Data.SqlClient.SqlConnection(connectionString);
            await c.OpenAsync();
            foreach (var batch in Blog.Core.Services.SqlBatchSplitter.Split(sql))
            {
                await using var cmd = new Microsoft.Data.SqlClient.SqlCommand(batch, c) { CommandTimeout = 300 };
                await cmd.ExecuteNonQueryAsync();
            }
        }
        async Task DropAsync()
        {
            Microsoft.Data.SqlClient.SqlConnection.ClearAllPools();
            await RunAsync(master, $"IF DB_ID('{ScratchDb}') IS NOT NULL BEGIN ALTER DATABASE [{ScratchDb}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{ScratchDb}]; END");
        }

        try { await DropAsync(); await RunAsync(master, $"CREATE DATABASE [{ScratchDb}]"); }
        catch (Microsoft.Data.SqlClient.SqlException ex) { _out.WriteLine("This login cannot create a scratch database; skipping. " + ex.Message); return; }

        WebApplicationFactory<Program>? site = null;
        try
        {
            var root = ListingHeadingSourceTests.RepoRoot();
            await RunAsync(scratch, await File.ReadAllTextAsync(Path.Combine(root, "DBScripts", "init.sql")));
            await RunAsync(scratch, await File.ReadAllTextAsync(Path.Combine(root, "Blog.Tests", "Fixtures", "ci-seed.sql")));

            site = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b.UseSetting("ConnectionStrings:DefaultConnection", scratch));
            using var scope = site.Services.CreateScope();
            var ownerId = (await scope.ServiceProvider.GetRequiredService<IUserRepository>().GetFirstAdminAsync())!.Id;
            var theme = scope.ServiceProvider.GetRequiredService<ICustomThemeSettingRepository>();
            var client = site.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

            var paths = new[] { "/", "/search?q=software", "/category/practice-management-software", "/tag/optical-pos" };
            var failures = new List<string>();
            foreach (var layout in layouts)
            {
                // The keys the theme screen's "apply layout" action writes. Navbar and footer stay on Neutral,
                // which exists for every layout; the heading comes from the listing view, not from them.
                await theme.SaveAllAsync(ownerId, new[] { "layout-index", "layout-postcard", "layout-post", "layout-page", "blog-layout" }
                    .Select(key => new Blog.Core.Domain.CustomThemeSetting { SettingGroup = "layout", SettingType = "select", SettingKey = key, SettingValue = layout }).ToList());

                foreach (var path in paths)
                {
                    var response = await client.GetAsync(path);
                    var html = await response.Content.ReadAsStringAsync();
                    if (!response.IsSuccessStatusCode) { failures.Add($"{layout} {path}: HTTP {(int)response.StatusCode}"); continue; }
                    if (path == "/") Assert.Contains("_Index_" + layout, MarkerFor(layout, html));
                    var count = Regex.Matches(html, @"<h1[\s>]").Count;
                    if (count != 1) failures.Add($"{layout} {path}: {count} h1 element(s)");
                }
            }
            _out.WriteLine($"{layouts.Count} layouts x {paths.Length} pages checked.");
            Assert.True(failures.Count == 0, "Listing pages without exactly one h1:\n" + string.Join("\n", failures));
        }
        finally
        {
            site?.Dispose();
            await DropAsync();
        }
    }

    // Proof that the layout under test is the one that rendered, so a silent fall-back to Neutral cannot
    // pass for twenty layouts: two different layouts must not produce the same home page.
    private static readonly Dictionary<string, string> Seen = new();
    private static string MarkerFor(string layout, string html)
    {
        var body = Regex.Replace(html, @"\s+", " ");
        lock (Seen)
        {
            Assert.False(Seen.Values.Contains(body), $"{layout} rendered the same home page as another layout; the layout did not switch.");
            Seen[layout] = body;
        }
        return "_Index_" + layout;
    }
}

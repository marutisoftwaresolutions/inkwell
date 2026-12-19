using Blog.Core.Services;
using Xunit;

namespace Blog.Tests;

/// <summary>
/// IndexNow submits a published post together with the archives that list it, and only archives the sitemap
/// would list (a thin tag archive answers noindex and is never submitted).
/// </summary>
public class IndexNowUrlsTests
{
    private const string Origin = "https://example.test";
    private static readonly Guid Parent = Guid.NewGuid(), Child = Guid.NewGuid(), Other = Guid.NewGuid();

    private static readonly (Guid Id, string Slug, Guid? ParentId)[] Categories =
    {
        (Parent, "software", null),
        (Child, "practice-management", Parent),
        (Other, "news", null),
    };

    private static IReadOnlyList<string> Urls(IEnumerable<Guid>? cats = null, IEnumerable<string>? tags = null,
        IEnumerable<(string, int)>? counts = null, string origin = Origin, string slug = "my-post") =>
        IndexNowUrls.ForPublishedPost(origin, slug, cats ?? Array.Empty<Guid>(), Categories,
            tags ?? Array.Empty<string>(), counts ?? Array.Empty<(string, int)>());

    [Fact]
    public void Post_and_home_page_are_always_sent()
    {
        Assert.Equal(new[] { $"{Origin}/my-post", $"{Origin}/" }, Urls());
        Assert.Equal(new[] { $"{Origin}/my-post", $"{Origin}/" }, Urls(origin: Origin + "/"));
    }

    [Fact]
    public void A_sub_category_brings_its_parent_archive()
    {
        var urls = Urls(cats: new[] { Child });
        Assert.Contains($"{Origin}/category/practice-management", urls);
        Assert.Contains($"{Origin}/category/software", urls);
        Assert.DoesNotContain($"{Origin}/category/news", urls);
    }

    [Fact]
    public void A_parent_and_child_both_assigned_are_sent_once_each()
    {
        var urls = Urls(cats: new[] { Child, Parent });
        Assert.Single(urls, u => u == $"{Origin}/category/software");
        Assert.Equal(urls.Count, urls.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public void A_parent_loop_does_not_hang()
    {
        Guid a = Guid.NewGuid(), b = Guid.NewGuid();
        var loop = new (Guid, string, Guid?)[] { (a, "a", b), (b, "b", a) };
        var urls = IndexNowUrls.ForPublishedPost(Origin, "p", new[] { a }, loop, Array.Empty<string>(), Array.Empty<(string, int)>());
        Assert.Contains($"{Origin}/category/a", urls);
        Assert.Contains($"{Origin}/category/b", urls);
    }

    [Fact]
    public void An_unknown_category_id_is_ignored()
    {
        Assert.Equal(2, Urls(cats: new[] { Guid.NewGuid() }).Count);
    }

    [Fact]
    public void Only_tags_at_the_indexable_threshold_are_sent()
    {
        var min = ArchiveIndexing.MinPostsForIndexableArchive;
        var urls = Urls(tags: new[] { "deep", "thin", "missing" },
            counts: new[] { ("Deep", min), ("thin", min - 1) });
        Assert.Contains($"{Origin}/tag/deep", urls);
        Assert.DoesNotContain(urls, u => u.EndsWith("/tag/thin"));
        Assert.DoesNotContain(urls, u => u.EndsWith("/tag/missing"));
    }

    [Theory]
    [InlineData("", "my-post")]
    [InlineData("  ", "my-post")]
    [InlineData(Origin, "")]
    public void Nothing_is_sent_without_an_origin_or_a_slug(string origin, string slug)
    {
        Assert.Empty(Urls(cats: new[] { Child }, origin: origin, slug: slug));
    }

    [Fact]
    public void A_run_covers_the_time_since_the_previous_successful_run_with_a_small_overlap()
    {
        var now = new DateTime(2026, 12, 14, 12, 0, 0, DateTimeKind.Utc);
        Assert.Equal((now.AddMinutes(-7), now), IndexNowSchedule.Window(now, now.AddMinutes(-5)));
        Assert.Equal((now - IndexNowSchedule.MaxLookback, now), IndexNowSchedule.Window(now, null));               // first run, or after a failure
        Assert.Equal((now - IndexNowSchedule.MaxLookback, now), IndexNowSchedule.Window(now, now.AddDays(-10)));   // a long outage is capped
        Assert.Equal((now, now), IndexNowSchedule.Window(now, now.AddHours(1)));                                   // a clock that went back never inverts it
    }

    [Theory]
    [InlineData("www.example.test", "https://www.example.test")]
    [InlineData("https://www.example.test/", "https://www.example.test")]
    [InlineData("http://intranet.test", "http://intranet.test")]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData(null, null)]
    public void The_job_sends_with_the_canonical_host_or_not_at_all(string? canonical, string? expected)
    {
        Assert.Equal(expected, IndexNowSchedule.Origin(canonical));
    }

    [Fact]
    public void Edits_send_the_archives_the_post_left_and_the_job_is_registered()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Directory.Build.props"))) dir = dir.Parent;
        var root = dir!.FullName;
        string Read(string rel) => File.ReadAllText(Path.Combine(root, rel));
        Assert.Contains("await PingIndexNowAsync(id, existingPost);", Read("Blog.Web/Controllers/PostsController.cs"));
        var api = Read("Blog.Web/Controllers/Api/PostsApiController.cs");
        Assert.Contains("Categories = existing.Categories.ToList(), Tags = existing.Tags.ToList()", api);
        Assert.Contains("?? existing, before);", api);
        Assert.Contains("post.Categories.Concat(earlier.Categories)", Read("Blog.Web/Services/IndexNowService.cs"));
        Assert.Contains("IScheduledJob, Blog.Web.Services.Jobs.IndexNowScheduledJob>", Read("Blog.Web/Program.cs"));
    }

    [Fact]
    public void No_IndexNow_submission_takes_its_address_from_the_Host_header()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Directory.Build.props"))) dir = dir.Parent;
        var root = dir!.FullName;
        var calls = 0;
        foreach (var file in new[] { "PostsController.cs", "PagesController.cs", "Api/PostsApiController.cs" })
        {
            var lines = File.ReadAllLines(Path.Combine(root, "Blog.Web/Controllers", file));
            for (var i = 0; i < lines.Length; i++)
            {
                if (!lines[i].Contains("_indexNow.") && !lines[i].Contains("publishedUrls.Add(")) continue;
                calls++;
                Assert.False(lines[i].Contains("Request.Host"), $"{file} line {i + 1} builds an IndexNow address from the Host header; use _indexNow.SiteOrigin(HttpContext).");
            }
        }
        Assert.True(calls >= 5, $"expected the five IndexNow call sites, found {calls}");
    }

    [Fact]
    public void The_controllers_submit_posts_with_their_archives()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Directory.Build.props"))) dir = dir.Parent;
        Assert.NotNull(dir);
        var root = dir!.FullName;
        foreach (var file in new[] { "Blog.Web/Controllers/PostsController.cs", "Blog.Web/Controllers/Api/PostsApiController.cs" })
        {
            var src = File.ReadAllText(Path.Combine(root, file));
            Assert.Contains("SubmitPostAsync(", src);
            Assert.DoesNotMatch(@"_indexNow\.SubmitAsync\(\$""\{Request\.Scheme\}://\{Request\.Host\}/\{\w+\.Slug\}""\)", src);
        }
        var blog = File.ReadAllText(Path.Combine(root, "Blog.Web/Controllers/BlogController.cs"));
        Assert.Contains("MinPostsForIndexableArchive = Blog.Core.Services.ArchiveIndexing.MinPostsForIndexableArchive", blog);
    }
}

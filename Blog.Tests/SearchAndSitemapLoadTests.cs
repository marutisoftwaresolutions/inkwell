using System.Net;
using Blog.Core.Interfaces;
using Blog.Core.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;

namespace Blog.Tests;

/// <summary>
/// Search is limited per address, and the sitemap and listing pages load only the columns they show.
/// </summary>
public class SearchRateLimitTests
{
    [Theory]
    [InlineData("GET", "/", "lens", null, true)]
    [InlineData("GET", "/", null, "lens", true)]
    [InlineData("GET", "/search", "lens", null, true)]
    [InlineData("GET", "/search/", null, "lens", true)]
    [InlineData("HEAD", "/search", "lens", null, true)]
    [InlineData("GET", "/", null, null, false)]          // the home page itself
    [InlineData("GET", "/", "  ", null, false)]
    [InlineData("GET", "/search", null, null, false)]    // an empty search page
    [InlineData("GET", "/category/news", "lens", null, false)]
    [InlineData("POST", "/search", "lens", null, false)]
    public void A_search_is_a_query_on_the_home_page_or_search_page(string method, string path, string? q, string? search, bool expected) =>
        Assert.Equal(expected, SearchRateLimit.IsSearch(method, path, q, search));

    [Theory]
    [InlineData("203.0.113.9", true)]
    [InlineData("2001:db8::1", true)]
    [InlineData("127.0.0.1", false)]
    [InlineData("10.1.2.3", false)]
    [InlineData("192.168.1.5", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Only_public_addresses_are_limited(string? address, bool limited) =>
        Assert.Equal(limited, SearchRateLimit.AppliesTo(address));
}

public class SearchRateLimitFlowTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;
    private readonly ITestOutputHelper _out;

    public SearchRateLimitFlowTests(WebApplicationFactory<Program> factory, ITestOutputHelper output)
    {
        _factory = factory;
        _out = output;
    }

    /// <summary>Gives every request the address named in a test header, as if it came from that address.</summary>
    private sealed class FakeAddress : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((ctx, nxt) =>
            {
                if (ctx.Request.Headers.TryGetValue("X-Test-Address", out var a)) ctx.Connection.RemoteIpAddress = IPAddress.Parse(a.ToString());
                return nxt(ctx);
            });
            next(app);
        };
    }

    [Fact]
    public async Task An_address_past_the_limit_is_told_to_wait_and_nobody_else_is()
    {
        if (!TestDatabase.Available(_factory)) { _out.WriteLine("Database unavailable; skipping."); return; }
        var app = _factory.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddTransient<IStartupFilter, FakeAddress>()));
        var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        Task<HttpResponseMessage> From(string address, string path)
        {
            var r = new HttpRequestMessage(HttpMethod.Get, path);
            r.Headers.Add("X-Test-Address", address);
            return client.SendAsync(r);
        }

        var reader = "203.0.113." + Random.Shared.Next(10, 250);
        for (var i = 0; i < SearchRateLimit.PerMinute; i++)
            Assert.NotEqual((HttpStatusCode)429, (await From(reader, "/search?q=lens+" + i)).StatusCode);

        var refused = await From(reader, "/search?q=one+more");
        Assert.Equal((HttpStatusCode)429, refused.StatusCode);
        Assert.Equal("60", refused.Headers.GetValues("Retry-After").Single());
        Assert.Equal(SearchRateLimit.Refusal, await refused.Content.ReadAsStringAsync());
        Assert.Equal((HttpStatusCode)429, (await From(reader, "/?search=also")).StatusCode);   // the same limit, whichever address form

        // The same address can still read the site, and another address can still search.
        Assert.Equal(HttpStatusCode.OK, (await From(reader, "/")).StatusCode);
        Assert.NotEqual((HttpStatusCode)429, (await From("198.51.100." + Random.Shared.Next(10, 250), "/search?q=lens")).StatusCode);
        // The site's own network is never limited.
        for (var i = 0; i < SearchRateLimit.PerMinute + 5; i++)
            Assert.NotEqual((HttpStatusCode)429, (await From("10.0.0.7", "/search?q=lens+" + i)).StatusCode);
    }
}

public class PostColumnTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;
    private readonly ITestOutputHelper _out;

    public PostColumnTests(WebApplicationFactory<Program> factory, ITestOutputHelper output)
    {
        _factory = factory;
        _out = output;
    }

    [Fact]
    public async Task Listings_leave_the_article_out_the_sitemap_takes_only_addresses_and_everything_else_is_unchanged()
    {
        if (!TestDatabase.Available(_factory)) { _out.WriteLine("Database unavailable; skipping."); return; }
        using var scope = _factory.Services.CreateScope();
        var posts = scope.ServiceProvider.GetRequiredService<IPostRepository>();
        PostFilter Filter(PostColumns c) => new() { Status = Blog.Core.Domain.PostStatus.Published, Page = 1, PageSize = 5, Columns = c };

        var all = await posts.GetPostsAsync(Filter(PostColumns.All));
        if (all.Items.Count == 0) { _out.WriteLine("No published posts; skipping."); return; }
        var lean = await posts.GetPostsAsync(Filter(PostColumns.WithoutBody));
        var urls = await posts.GetPostsAsync(Filter(PostColumns.UrlsOnly));

        Assert.Equal(all.Items.Select(p => p.Id), lean.Items.Select(p => p.Id));
        Assert.Equal(all.Items.Select(p => p.Id), urls.Items.Select(p => p.Id));
        Assert.Equal(all.TotalItems, lean.TotalItems);

        for (var i = 0; i < all.Items.Count; i++)
        {
            var full = all.Items[i]; var card = lean.Items[i]; var url = urls.Items[i];
            // A card has everything a card shows, and no article.
            Assert.Null(card.Html);
            Assert.Null(card.Markdown);
            Assert.Equal(full.Title, card.Title);
            Assert.Equal(full.Plaintext, card.Plaintext);          // the excerpt
            Assert.Equal(full.MetaDescription, card.MetaDescription);
            Assert.Equal(full.FeatureImage, card.FeatureImage);
            Assert.Equal(full.RoundupJson, card.RoundupJson);      // the Verdict layout lists roundups first
            Assert.Equal(full.AuthorName, card.AuthorName);
            Assert.Equal(full.CommentCount, card.CommentCount);
            Assert.Equal(full.Categories.Select(c => c.Slug), card.Categories.Select(c => c.Slug));
            Assert.False(string.IsNullOrEmpty(full.Html), "The full query should still carry the article (the feed and llms-full.txt need it).");

            // A sitemap entry has its address, dates and picture, and nothing heavy.
            Assert.Equal(full.Slug, url.Slug);
            Assert.Equal(full.UpdatedAt, url.UpdatedAt);
            Assert.Equal(full.FeatureImage, url.FeatureImage);
            Assert.Null(url.Html);
            Assert.Null(url.Plaintext);
        }

        // The sitemap still lists every published post.
        var client = _factory.CreateClient();
        var xml = await client.GetStringAsync("/sitemap.xml");
        var listed = xml.Contains("<sitemapindex") ? await client.GetStringAsync("/sitemap-posts-1.xml") : xml;
        foreach (var p in all.Items) Assert.Contains("/" + p.Slug + "</loc>", listed);
    }

    [Fact]
    public void The_public_listings_and_the_sitemap_ask_for_less_and_the_feed_still_asks_for_everything()
    {
        var blog = File.ReadAllText(Path.Combine(ListingHeadingSourceTests.RepoRoot(), "Blog.Web", "Controllers", "BlogController.cs"));
        Assert.Equal(3, System.Text.RegularExpressions.Regex.Matches(blog, @"Columns = PostColumns\.UrlsOnly").Count);
        Assert.Equal(4, System.Text.RegularExpressions.Regex.Matches(blog, @"Columns = PostColumns\.WithoutBody").Count);   // home, category, tag, author
        var feed = blog[blog.IndexOf("[HttpGet(\"feed\")]", StringComparison.Ordinal)..];
        feed = feed[..feed.IndexOf("[HttpGet(", 10, StringComparison.Ordinal)];
        Assert.DoesNotContain("PostColumns", feed);
    }
}

public class StaticAssetCachingTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;
    public StaticAssetCachingTests(WebApplicationFactory<Program> factory) => _factory = factory;

    [Fact]
    public async Task A_versioned_file_is_kept_for_a_year_and_an_unversioned_one_is_not()
    {
        var client = _factory.CreateClient();
        var versioned = await client.GetAsync("/css/inkwell.css?v=abc123");
        Assert.Equal(HttpStatusCode.OK, versioned.StatusCode);
        Assert.Equal("public, max-age=31536000, immutable", versioned.Headers.CacheControl?.ToString());
        var plain = await client.GetAsync("/css/inkwell.css");
        Assert.DoesNotContain("immutable", plain.Headers.CacheControl?.ToString() ?? "");
    }

    [Fact]
    public void Reader_pages_load_no_script_they_do_not_use_and_every_layout_asset_is_versioned()
    {
        var views = Path.Combine(ListingHeadingSourceTests.RepoRoot(), "Blog.Web", "Views", "Shared");
        var reader = File.ReadAllText(Path.Combine(views, "_PublicLayout.cshtml"));
        Assert.DoesNotContain("htmx", reader);   // 48 KB, loaded without defer, used by no reader page
        foreach (var layout in new[] { "_PublicLayout.cshtml", "_AdminLayout.cshtml" })
        {
            var source = File.ReadAllText(Path.Combine(views, layout));
            var unversioned = System.Text.RegularExpressions.Regex.Matches(source, "<(?:script|link)[^>]+(?:src|href)=\"~/[^\"]+\"[^>]*>")
                .Select(m => m.Value)
                // A font preload must name exactly the address the font style sheet asks for, or the font is fetched twice.
                .Where(tag => !tag.Contains("asp-append-version") && !tag.Contains("rel=\"preload\"")).ToList();
            Assert.True(unversioned.Count == 0, layout + ": assets without asp-append-version, so they cannot be cached long: " + string.Join(" ", unversioned));
        }
    }
}

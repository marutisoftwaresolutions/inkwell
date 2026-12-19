using Blog.Core.Domain;
using Blog.Web.Services.Import;
using Xunit;

namespace Blog.Tests;

public class GhostImporterTests : IDisposable
{
    private readonly string _file;

    // Minimal Ghost export: 1 site url, 1 tag, 1 internal (#) tag to skip, 1 published post (html) with
    // a feature image + inline __GHOST_URL__ image, 1 page, tagged, plus a lexical-only draft post.
    private const string SampleJson = """
{
  "db": [
    {
      "meta": { "exported_on": 1700000000000, "version": "5.0" },
      "data": {
        "posts": [
          {
            "id": "p1", "title": "Hello Ghost", "slug": "hello-ghost", "type": "post", "status": "published",
            "published_at": "2023-02-01T10:00:00.000Z", "feature_image": "__GHOST_URL__/content/images/2023/02/hero.jpg",
            "meta_title": "Hello Meta", "meta_description": "Hello desc",
            "html": "<p>Hi <img src=\"__GHOST_URL__/content/images/2023/02/inline.jpg\"></p>"
          },
          {
            "id": "p2", "title": "About", "slug": "about", "type": "page", "status": "published",
            "published_at": "2023-01-01T00:00:00.000Z", "html": "<p>About us</p>"
          },
          {
            "id": "p3", "title": "Draft One", "slug": "draft-one", "type": "post", "status": "draft",
            "lexical": "{\"root\":{\"children\":[{\"type\":\"paragraph\",\"children\":[{\"type\":\"text\",\"text\":\"Lexical body\"}]}]}}"
          }
        ],
        "tags": [
          { "id": "t1", "name": "News", "slug": "news" },
          { "id": "t2", "name": "#internal", "slug": "hash-internal" }
        ],
        "posts_tags": [ { "post_id": "p1", "tag_id": "t1", "sort_order": 0 } ],
        "users": [ { "id": "u1", "name": "Jane", "slug": "jane", "email": "jane@example.com" } ],
        "settings": [ { "key": "url", "value": "https://ghost.example.com" } ]
      }
    }
  ]
}
""";

    public GhostImporterTests()
    {
        _file = Path.Combine(Path.GetTempPath(), $"ghost-{Guid.NewGuid():N}.json");
        File.WriteAllText(_file, SampleJson);
    }

    public void Dispose()
    {
        try { if (File.Exists(_file)) File.Delete(_file); } catch { }
    }

    [Fact]
    public void Analyze_accepts_valid_ghost_json()
    {
        var m = new GhostImporter().Analyze(_file);
        Assert.Equal(ImportSource.Ghost, m.Source);
        Assert.Equal("Ghost JSON", m.DetectedFormat);
        Assert.DoesNotContain(m.Warnings, w => w.Contains("site address"));
    }

    [Fact]
    public void ReadRecords_maps_types_tags_pages_and_resolves_ghost_urls()
    {
        var records = new GhostImporter().ReadRecords(_file).ToList();

        Assert.Equal(1, records.Count(r => r.Type == ImportItemType.Tag));            // internal #tag skipped
        Assert.Equal(1, records.Count(r => r.Type == ImportItemType.Author));
        Assert.Equal(2, records.Count(r => r.Type == ImportItemType.Post));           // published + draft
        Assert.Equal(1, records.Count(r => r.Type == ImportItemType.Page));
        Assert.Equal(2, records.Count(r => r.Type == ImportItemType.Image));          // feature + inline (deduped)

        // __GHOST_URL__ resolved to the site url in image records.
        Assert.Contains(records, r => r.Type == ImportItemType.Image && r.SourceId == "https://ghost.example.com/content/images/2023/02/hero.jpg");
        Assert.Contains(records, r => r.Type == ImportItemType.Image && r.SourceId == "https://ghost.example.com/content/images/2023/02/inline.jpg");

        var hello = Assert.IsType<ParsedPost>(records.First(r => r.Type == ImportItemType.Post && r.SourceId == "p1").Payload);
        Assert.Equal("hello-ghost", hello.Slug);
        Assert.Equal("publish", hello.Status);
        Assert.Contains("news", hello.TagSlugs);
        Assert.Equal("https://ghost.example.com/content/images/2023/02/hero.jpg", hello.FeatureImageUrl);
        Assert.Equal("https://ghost.example.com/hello-ghost/", hello.OriginalLink);
    }

    [Fact]
    public void ReadRecords_converts_lexical_body_when_no_html()
    {
        var records = new GhostImporter().ReadRecords(_file).ToList();
        var draft = Assert.IsType<ParsedPost>(records.First(r => r.Type == ImportItemType.Post && r.SourceId == "p3").Payload);
        Assert.Contains("Lexical body", draft.Html);
        Assert.Contains("<p>", draft.Html);
    }

    [Fact]
    public void Without_a_site_url_the_placeholder_becomes_a_site_relative_path_and_never_reaches_the_body()
    {
        // Same export without its settings: Ghost exports made by hand or by older tools often lack the url.
        var json = SampleJson.Replace("\"settings\": [ { \"key\": \"url\", \"value\": \"https://ghost.example.com\" } ]", "\"settings\": []")
                             .Replace("<p>Hi <img", "<p>See <a href=\\\"__GHOST_URL__/about/\\\">about</a>. Hi <img");
        Assert.DoesNotContain("ghost.example.com", json);
        var file = Path.Combine(Path.GetTempPath(), $"ghost-nourl-{Guid.NewGuid():N}.json");
        File.WriteAllText(file, json);
        try
        {
            Assert.Contains(new GhostImporter().Analyze(file).Warnings, w => w.Contains("does not record its site address"));

            var records = new GhostImporter().ReadRecords(file).ToList();
            var hello = Assert.IsType<ParsedPost>(records.First(r => r.Type == ImportItemType.Post && r.SourceId == "p1").Payload);
            Assert.DoesNotContain("__GHOST_URL__", hello.Html);
            Assert.Contains("src=\"/content/images/2023/02/inline.jpg\"", hello.Html);
            Assert.Contains("href=\"/about/\"", hello.Html);
            Assert.Equal("/content/images/2023/02/hero.jpg", hello.FeatureImageUrl);
            Assert.Null(hello.OriginalLink);

            // Images are still queued (and so imported from a ZIP's content/images folder and undone with the job).
            Assert.Contains(records, r => r.Type == ImportItemType.Image && r.SourceId == "/content/images/2023/02/hero.jpg" && r.Title == "hero.jpg");
            Assert.Contains(records, r => r.Type == ImportItemType.Image && r.SourceId == "/content/images/2023/02/inline.jpg");
            Assert.All(records, r => Assert.DoesNotContain("__GHOST_URL__", System.Text.Json.JsonSerializer.Serialize(r.Payload, r.Payload.GetType())));
        }
        finally { File.Delete(file); }
    }

    [Theory]
    [InlineData("__GHOST_URL__/content/images/a.png", "https://g.example", "https://g.example/content/images/a.png")]
    [InlineData("__GHOST_URL__/content/images/a.png", "https://g.example/", "https://g.example/content/images/a.png")]
    [InlineData("__GHOST_URL__/content/images/a.png", null, "/content/images/a.png")]
    [InlineData("__GHOST_URL__/content/images/a.png", " ", "/content/images/a.png")]
    [InlineData("<a href=\"__GHOST_URL__/\">home</a>", null, "<a href=\"/\">home</a>")]
    [InlineData("no placeholder", null, "no placeholder")]
    public void The_placeholder_is_always_replaced(string value, string? baseUrl, string expected) =>
        Assert.Equal(expected, GhostImporter.ResolveGhostUrls(value, baseUrl));

    [Fact]
    public void Image_extraction_takes_ghost_relative_paths_but_no_other_relative_address()
    {
        var urls = new HtmlRewriter().ExtractImageUrls(
            "<img src=\"/content/images/2023/a.png\"><img src=\"https://x.example/b.png\"><img src=\"/wp-content/c.png\">" +
            "<img src=\"//evil.example/content/images/d.png\"><img src=\"content/images/e.png\"><img src=\"__GHOST_URL__/content/images/f.png\">");
        Assert.Equal(new[] { "/content/images/2023/a.png", "https://x.example/b.png" }, urls);
    }
}

using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Blog.Core.Domain;

namespace Blog.Web.Services.Import;

/// <summary>
/// Parses a Ghost JSON export (<c>db[0].data.{posts,tags,posts_tags,users,posts_authors,settings}</c>).
/// Accepts a raw <c>.json</c> or a <c>.zip</c> (the JSON entry is extracted). Post bodies use the
/// rendered <c>html</c> when present, otherwise a best-effort Lexical/Mobiledoc → HTML conversion
/// (rich formatting may be simplified — surfaced as a warning). Ghost <c>__GHOST_URL__</c> placeholders
/// are resolved to the export's site URL so images can be downloaded and localised; when the export does
/// not record its site URL they become site-relative paths (<c>/content/images/…</c>, <c>/a-post/</c>), so
/// the placeholder itself never reaches a published body and images still come from a ZIP's own folder.
///
/// LIMITATION: images that only exist in a separate <c>content/images</c> export folder (not fetchable
/// by URL) are not yet ingested — that (images-zip) is a follow-up. Ghost exports carry no comments.
/// </summary>
public class GhostImporter : IContentImporter
{
    public ImportSource Source => ImportSource.Ghost;

    public ImportManifest Analyze(string filePath)
    {
        using var doc = LoadDocument(filePath);
        if (!TryGetData(doc, out var data) || !data.TryGetProperty("posts", out _))
            throw new InvalidDataException("Not a Ghost export (missing db[0].data.posts).");

        var manifest = new ImportManifest { Source = ImportSource.Ghost, DetectedFormat = "Ghost JSON" };
        // Flag the content format so the operator knows fidelity may vary.
        if (data.TryGetProperty("posts", out var posts) && posts.ValueKind == JsonValueKind.Array)
        {
            var first = posts.EnumerateArray().FirstOrDefault();
            if (first.ValueKind == JsonValueKind.Object)
            {
                var hasHtml = first.TryGetProperty("html", out var h) && h.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(h.GetString());
                if (!hasHtml) manifest.Warnings.Add("This export has no finished HTML for its posts, so their text is rebuilt from Ghost's editor format. Headings and paragraphs come across; lists, images, embeds and formatting such as bold or links may not. Check a few posts after importing.");
            }
            if (string.IsNullOrWhiteSpace(ResolveSiteUrl(data)))
                manifest.Warnings.Add("This export does not record its site address. Links between its posts become addresses on this site (for example /a-post/), and images are imported only from the ZIP's content/images folder.");
            // Posts written in Markdown (Ghost Markdown cards) can stay Markdown posts (ADR-0022).
            manifest.MarkdownPosts = posts.EnumerateArray().Count(x => x.ValueKind == JsonValueKind.Object && GhostContent.MarkdownSource(x) is not null);
        }
        return manifest;
    }

    public IEnumerable<ParsedRecord> ReadRecords(string filePath)
    {
        using var doc = LoadDocument(filePath);
        if (!TryGetData(doc, out var data)) yield break;

        var baseUrl = ResolveSiteUrl(data);

        // ── Tags (→ Inkwell tags), skipping Ghost internal tags (#hash / slug hash-*). ──
        var tagSlugById = new Dictionary<string, string>();
        if (data.TryGetProperty("tags", out var tags) && tags.ValueKind == JsonValueKind.Array)
        {
            foreach (var t in tags.EnumerateArray())
            {
                var id = Str(t, "id");
                var slug = Str(t, "slug");
                var name = Str(t, "name");
                if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(slug) || string.IsNullOrWhiteSpace(name)) continue;
                if (name!.StartsWith("#") || slug!.StartsWith("hash-")) continue; // internal tag
                tagSlugById[id!] = slug!;
                yield return new ParsedRecord
                {
                    Type = ImportItemType.Tag, Ordinal = 2, SourceId = slug!, Title = name,
                    Payload = new ParsedTerm { Name = name!, Slug = slug!, IsTag = true }
                };
            }
        }

        // post_id → [tag slug] (ordered by sort_order).
        var postTagSlugs = new Dictionary<string, List<string>>();
        if (data.TryGetProperty("posts_tags", out var pt) && pt.ValueKind == JsonValueKind.Array)
        {
            foreach (var row in pt.EnumerateArray())
            {
                var postId = Str(row, "post_id");
                var tagId = Str(row, "tag_id");
                if (postId == null || tagId == null || !tagSlugById.TryGetValue(tagId, out var slug)) continue;
                if (!postTagSlugs.TryGetValue(postId, out var list)) postTagSlugs[postId] = list = new();
                list.Add(slug);
            }
        }

        // ── Authors (parsed for completeness; posts are attributed to the importing admin). ──
        if (data.TryGetProperty("users", out var users) && users.ValueKind == JsonValueKind.Array)
        {
            foreach (var u in users.EnumerateArray())
            {
                var slug = Str(u, "slug") ?? Str(u, "id");
                var name = Str(u, "name");
                if (string.IsNullOrWhiteSpace(slug) || string.IsNullOrWhiteSpace(name)) continue;
                yield return new ParsedRecord
                {
                    Type = ImportItemType.Author, Ordinal = 0, SourceId = slug!, Title = name,
                    Payload = new ParsedAuthor { Login = slug!, DisplayName = name!, Email = Str(u, "email") }
                };
            }
        }

        // ── Posts / pages + their images. ──
        var seenImages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (data.TryGetProperty("posts", out var posts) && posts.ValueKind == JsonValueKind.Array)
        {
            foreach (var p in posts.EnumerateArray())
            {
                var postId = Str(p, "id") ?? Guid.NewGuid().ToString();
                var title = Str(p, "title") ?? "(untitled)";
                var slug = Str(p, "slug");
                var isPage = (Str(p, "type") ?? "").Equals("page", StringComparison.OrdinalIgnoreCase)
                             || (p.TryGetProperty("page", out var pg) && pg.ValueKind == JsonValueKind.True);
                var ghostStatus = (Str(p, "status") ?? "published").ToLowerInvariant();
                var status = ghostStatus switch { "published" => "publish", "scheduled" => "future", _ => "draft" };

                var markdown = ResolveGhostUrls(GhostContent.MarkdownSource(p), baseUrl);
                var html = ResolveGhostUrls(GhostContent.ToHtml(p), baseUrl);
                var feature = ResolveGhostUrls(Str(p, "feature_image"), baseUrl);

                // Emit image records (feature + inline), deduped across the whole export.
                foreach (var url in EnumerateImageUrls(feature, html))
                    if ((url.StartsWith("http", StringComparison.OrdinalIgnoreCase) || IsRelativeGhostImage(url)) && seenImages.Add(url))
                        yield return new ParsedRecord
                        {
                            Type = ImportItemType.Image, Ordinal = 3, SourceId = url,
                            Title = Path.GetFileName(Uri.TryCreate(url, UriKind.Absolute, out var abs) ? abs.LocalPath : url.Split('?', '#')[0]),
                            Payload = new ParsedImage { Url = url }
                        };

                var post = new ParsedPost
                {
                    Title = title,
                    Slug = slug,
                    Html = html,
                    Excerpt = Str(p, "custom_excerpt"),
                    Markdown = markdown,
                    Status = status,
                    PublishedAt = ParseDate(Str(p, "published_at")),
                    AuthorLogin = null,
                    OriginalLink = !string.IsNullOrWhiteSpace(baseUrl) && !string.IsNullOrWhiteSpace(slug) ? $"{baseUrl!.TrimEnd('/')}/{slug}/" : null,
                    TagSlugs = postTagSlugs.TryGetValue(postId, out var ts) ? ts : new(),
                    FeatureImageUrl = feature,
                    MetaTitle = Str(p, "meta_title"),
                    MetaDescription = Str(p, "meta_description"),
                    IsPage = isPage
                };
                yield return new ParsedRecord
                {
                    Type = isPage ? ImportItemType.Page : ImportItemType.Post,
                    Ordinal = isPage ? 5 : 4, SourceId = postId, Title = title, Payload = post
                };
            }
        }
    }

    // ── helpers ──────────────────────────────────────────────────────────────

    private static IEnumerable<string> EnumerateImageUrls(string? feature, string? html)
    {
        if (!string.IsNullOrWhiteSpace(feature)) yield return feature!;
        foreach (var u in new HtmlRewriter().ExtractImageUrls(html)) yield return u;
    }

    /// <summary>
    /// Largest JSON export read out of a ZIP once unpacked: the same as the largest file the upload accepts,
    /// so a compressed upload can never cost more memory than an uncompressed one. Until 2026-12-13 the entry
    /// was copied into memory whole with no limit; a 700 KB ZIP holding 700 MB of JSON took the process to
    /// 2.4 GB, and the configure page repeated it on every view.
    /// </summary>
    public const long MaxJsonBytes = Controllers.ImportController.MaxUploadBytes;

    private static JsonDocument LoadDocument(string filePath) => LoadDocument(filePath, MaxJsonBytes);

    /// <summary>Opens the export; <paramref name="maxJsonBytes"/> limits a ZIP's JSON entry (a parameter so tests need no huge file).</summary>
    public static JsonDocument LoadDocument(string filePath, long maxJsonBytes)
    {
        if (filePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            using var zip = ZipFile.OpenRead(filePath);
            var entry = zip.Entries.FirstOrDefault(e => e.FullName.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                        ?? throw new InvalidDataException("Zip contains no .json export.");
            // The declared size is checked first (cheap), but it is written by whoever made the ZIP, so the
            // stream is also counted as it is read and stops at the limit whatever the header says.
            if (entry.Length > maxJsonBytes) throw TooLarge(maxJsonBytes);
            using var s = new LimitedReadStream(entry.Open(), maxJsonBytes, () => TooLarge(maxJsonBytes));
            // Parsed straight from the archive: no second copy in a MemoryStream.
            return JsonDocument.Parse(s);
        }
        using var fs = File.OpenRead(filePath);
        return JsonDocument.Parse(fs);
    }

    private static InvalidDataException TooLarge(long maxJsonBytes) =>
        new($"The JSON export inside this ZIP is larger than {maxJsonBytes / (1024 * 1024)} MB once unpacked, the most an import accepts.");

    private static bool TryGetData(JsonDocument doc, out JsonElement data)
    {
        data = default;
        if (doc.RootElement.TryGetProperty("db", out var db) && db.ValueKind == JsonValueKind.Array)
        {
            var first = db.EnumerateArray().FirstOrDefault();
            if (first.ValueKind == JsonValueKind.Object && first.TryGetProperty("data", out data))
                return data.ValueKind == JsonValueKind.Object;
        }
        // Some exports put "data" at the root.
        if (doc.RootElement.TryGetProperty("data", out data) && data.ValueKind == JsonValueKind.Object)
            return true;
        return false;
    }

    private static string? ResolveSiteUrl(JsonElement data)
    {
        if (!data.TryGetProperty("settings", out var settings)) return null;
        if (settings.ValueKind == JsonValueKind.Array)
        {
            foreach (var s in settings.EnumerateArray())
                if (string.Equals(Str(s, "key"), "url", StringComparison.OrdinalIgnoreCase))
                    return Str(s, "value");
        }
        else if (settings.ValueKind == JsonValueKind.Object && settings.TryGetProperty("url", out var u))
        {
            return u.GetString();
        }
        return null;
    }

    /// <summary>
    /// Replaces Ghost's <c>__GHOST_URL__</c> placeholder with the export's site URL, or with nothing when the
    /// export does not record one, which leaves a site-relative path (<c>__GHOST_URL__/x/</c> becomes <c>/x/</c>).
    /// </summary>
    public static string? ResolveGhostUrls(string? value, string? baseUrl)
    {
        if (string.IsNullOrEmpty(value)) return value;
        return value.Replace("__GHOST_URL__", string.IsNullOrWhiteSpace(baseUrl) ? "" : baseUrl!.TrimEnd('/'));
    }

    /// <summary>A site-relative Ghost image path, the form images take when the export has no site URL.</summary>
    private static bool IsRelativeGhostImage(string url) =>
        url.StartsWith("/content/images/", StringComparison.OrdinalIgnoreCase);

    private static string? Str(JsonElement el, string prop) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;

    private static DateTime? ParseDate(string? raw) =>
        DateTime.TryParse(raw, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var dt)
            ? dt : null;
}

/// <summary>Best-effort Ghost body → HTML: prefers rendered <c>html</c>, else converts Lexical/Mobiledoc.</summary>
internal static class GhostContent
{
    public static string ToHtml(JsonElement post)
    {
        var html = post.TryGetProperty("html", out var h) && h.ValueKind == JsonValueKind.String ? h.GetString() : null;
        if (!string.IsNullOrWhiteSpace(html)) return html!;
        // No rendered HTML but a Markdown source: render it properly rather than flattening the cards.
        var markdown = MarkdownSource(post);
        if (markdown is not null) return Blog.Core.Services.MarkdownRenderer.ToHtml(markdown);

        try
        {
            if (post.TryGetProperty("lexical", out var lex) && lex.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(lex.GetString()))
                return FromLexical(lex.GetString()!);
            if (post.TryGetProperty("mobiledoc", out var mob) && mob.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(mob.GetString()))
                return FromMobiledoc(mob.GetString()!);
        }
        catch { /* fall through */ }
        return "";
    }

    private const string MarkdownSeparator = "\n\n";

    /// <summary>
    /// The post's Markdown source, when it was written in Markdown: Ghost 0.x's <c>markdown</c> field, or a
    /// Mobiledoc or Lexical document made only of Markdown cards (how Ghost 1–5 store Markdown posts).
    /// Null for anything else, so a mixed document is never reduced to its Markdown parts.
    /// </summary>
    public static string? MarkdownSource(JsonElement post)
    {
        try
        {
            if (post.TryGetProperty("markdown", out var md) && md.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(md.GetString()))
                return md.GetString();

            if (post.TryGetProperty("mobiledoc", out var mob) && mob.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(mob.GetString()))
            {
                using var doc = JsonDocument.Parse(mob.GetString()!);
                var root = doc.RootElement;
                if (!root.TryGetProperty("cards", out var cards) || !root.TryGetProperty("sections", out var sections)) return null;
                var cardList = cards.EnumerateArray().ToList();
                var parts = new List<string>();
                foreach (var s in sections.EnumerateArray())
                {
                    var a = s.EnumerateArray().ToArray();
                    // A card section is [10, cardIndex]; anything else (markup, lists, images) means it is not pure Markdown.
                    if (a.Length < 2 || a[0].GetInt32() != 10) return null;
                    var card = cardList[a[1].GetInt32()].EnumerateArray().ToArray();
                    if (card.Length < 2 || card[0].GetString() != "markdown") return null;
                    if (card[1].TryGetProperty("markdown", out var text) && text.ValueKind == JsonValueKind.String) parts.Add(text.GetString()!);
                }
                return parts.Count > 0 ? string.Join(MarkdownSeparator, parts) : null;
            }

            if (post.TryGetProperty("lexical", out var lex) && lex.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(lex.GetString()))
            {
                using var doc = JsonDocument.Parse(lex.GetString()!);
                if (!doc.RootElement.TryGetProperty("root", out var root) || !root.TryGetProperty("children", out var children)) return null;
                var parts = new List<string>();
                foreach (var node in children.EnumerateArray())
                {
                    if (!node.TryGetProperty("type", out var t) || t.GetString() != "markdown") return null;
                    if (node.TryGetProperty("markdown", out var text) && text.ValueKind == JsonValueKind.String) parts.Add(text.GetString()!);
                }
                return parts.Count > 0 ? string.Join(MarkdownSeparator, parts) : null;
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or IndexOutOfRangeException or ArgumentOutOfRangeException) { }
        return null;
    }

    private static string FromLexical(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("root", out var root) || !root.TryGetProperty("children", out var children))
            return "";
        var sb = new StringBuilder();
        foreach (var node in children.EnumerateArray())
        {
            var type = node.TryGetProperty("type", out var t) ? t.GetString() : null;
            var text = LexicalText(node);
            switch (type)
            {
                case "heading":
                    var tag = node.TryGetProperty("tag", out var hg) ? hg.GetString() : "h2";
                    sb.Append($"<{tag}>{text}</{tag}>"); break;
                case "quote": sb.Append($"<blockquote>{text}</blockquote>"); break;
                case "listitem": sb.Append($"<li>{text}</li>"); break;
                case "list":
                    var lt = node.TryGetProperty("listType", out var l) && l.GetString() == "number" ? "ol" : "ul";
                    sb.Append($"<{lt}>{LexicalText(node)}</{lt}>"); break;
                default:
                    if (!string.IsNullOrWhiteSpace(text)) sb.Append($"<p>{text}</p>"); break;
            }
        }
        return sb.ToString();
    }

    private static string LexicalText(JsonElement node)
    {
        var sb = new StringBuilder();
        if (node.TryGetProperty("text", out var txt) && txt.ValueKind == JsonValueKind.String)
            sb.Append(System.Net.WebUtility.HtmlEncode(txt.GetString()));
        if (node.TryGetProperty("children", out var kids) && kids.ValueKind == JsonValueKind.Array)
            foreach (var k in kids.EnumerateArray()) sb.Append(LexicalText(k));
        return sb.ToString();
    }

    private static string FromMobiledoc(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("sections", out var sections) || sections.ValueKind != JsonValueKind.Array)
            return "";
        var sb = new StringBuilder();
        foreach (var section in sections.EnumerateArray())
        {
            // Markup section: [1, "p", [ [openMarkups, close, "text"], ... ]]
            if (section.ValueKind != JsonValueKind.Array) continue;
            var arr = section.EnumerateArray().ToArray();
            if (arr.Length < 3 || arr[0].GetInt32() != 1) continue; // only markup sections
            var tag = arr[1].GetString() ?? "p";
            var text = new StringBuilder();
            foreach (var marker in arr[2].EnumerateArray())
            {
                var m = marker.EnumerateArray().ToArray();
                if (m.Length >= 3 && m[2].ValueKind == JsonValueKind.String)
                    text.Append(System.Net.WebUtility.HtmlEncode(m[2].GetString()));
            }
            if (text.Length > 0) sb.Append($"<{tag}>{text}</{tag}>");
        }
        return sb.ToString();
    }
}

using Xunit;
using System.Text.RegularExpressions;

namespace Blog.Tests;

/// <summary>
/// Tables in a post body: a wide table scrolls inside its frame instead of squeezing every column to a
/// word, the frame can be scrolled from the keyboard, and the reader is told when it scrolls.
/// Found on a live five-column table whose headers stayed on one line and whose last column was cut off.
/// </summary>
public class PostTableTests
{
    private static string Read(params string[] parts) =>
        File.ReadAllText(Path.Combine(new[] { ListingHeadingSourceTests.RepoRoot() }.Concat(parts).ToArray()));

    private static string Rule(string css, string selector)
    {
        var m = Regex.Match(css, Regex.Escape(selector) + @"\s*\{(?<body>[^}]*)\}");
        Assert.True(m.Success, "rule not found: " + selector);
        return m.Groups["body"].Value;
    }

    [Fact]
    public void Headers_wrap_and_cells_keep_a_readable_width()
    {
        var css = Read("Blog.Web", "wwwroot", "css", "neutral-blog.css");
        var th = Rule(css, ".blog-table th");
        Assert.DoesNotContain("nowrap", th);
        Assert.Contains("white-space: normal", th);
        Assert.Contains("min-width", Rule(css, ".blog-table td"));
        // The no-script fallback follows the same two rules.
        Assert.DoesNotContain("nowrap", Rule(css, ".ink-essay-body table:not(.blog-table) th"));
        Assert.Contains("min-width", Rule(css, ".ink-essay-body table:not(.blog-table) td"));
        Assert.Contains("overflow-x: auto", Rule(css, ".blog-table-wrap"));
    }

    [Fact]
    public void Posts_put_the_boxes_the_contents_and_the_body_in_one_reading_column()
    {
        // The boxes and "On this page" filled the 56rem article while the body stopped at 640px, so no
        // right edge lined up. One wrapper now holds all of them at --measure-prose.
        // The title and feature image then still filled the article, so the picture overhung the text by
        // a third; they are in the same column now, and only the related-posts grid is wider.
        // A centred 640px column then floated far from the breadcrumb on wide screens (owner, 2026-12-13).
        // Neutral is now an article column at the breadcrumb's edge plus a sticky sidebar.
        var view = Read("Blog.Web", "Views", "Blog", "_Post_Neutral.cshtml");
        string Between(string from, string to)
        {
            var s = view.IndexOf(from, StringComparison.Ordinal);
            Assert.True(s >= 0, $"missing {from}");
            var e = view.IndexOf(to, s, StringComparison.Ordinal);
            Assert.True(e > s, $"missing {to} after {from}");
            return view[s..e];
        }
        var head = Between("<div class=\"ink-post-head\">", "<div class=\"ink-post-aside\">");
        foreach (var part in new[] { "<h1", "Model.FeatureImage", "_AnswerCapsule" }) Assert.Contains(part, head);
        var aside = Between("<div class=\"ink-post-aside\">", "<div class=\"ink-post-main\">");
        foreach (var part in new[] { "_TableOfContents", "_KeyFacts" }) Assert.Contains(part, aside);
        var main = Between("<div class=\"ink-post-main\">", "end of the article column");
        foreach (var part in new[] { "_CustomFieldDetails", "_HowTo", "data-reading-body", "Frequently Asked Questions" }) Assert.Contains(part, main);
        Assert.DoesNotContain("ink-measure-prose", main);   // the body takes the column's full width
        Assert.Contains("ink-post-related", view[view.IndexOf("end of the article column", StringComparison.Ordinal)..]);
        Assert.Equal(1, Regex.Matches(view, "<partial name=\"_TableOfContents\"").Count);
        Assert.Equal(1, Regex.Matches(view, "<partial name=\"_KeyFacts\"").Count);

        var css = Read("Blog.Web", "wwwroot", "css", "inkwell.css");
        Assert.Contains("var(--measure-prose", Rule(css, ".ink-reading-column"));
        var grid = Rule(css, ".ink-post-grid");
        Assert.Contains("\"head\" \"aside\" \"main\" \"related\"", grid);   // phones: sidebar before the body
        Assert.Contains("\"head aside\" \"main aside\" \"related related\"", css);
        // Only "On this page" sticks; the key facts scroll away, so the sidebar never needs its own scrollbar.
        Assert.Contains(".ink-post-aside__sticky { position: sticky;", css);
        Assert.True(aside.IndexOf("_KeyFacts", StringComparison.Ordinal) < aside.IndexOf("ink-post-aside__sticky", StringComparison.Ordinal));
        Assert.Contains("_TableOfContents", aside[aside.IndexOf("ink-post-aside__sticky", StringComparison.Ordinal)..]);

        // Magazine uses the same column + sidebar grid (owner, 2026-12-13), inside the navbar's container.
        var magazine = Read("Blog.Web", "Views", "Blog", "_Post_Magazine.cshtml");
        string MagBetween(string from, string to)
        {
            var s = magazine.IndexOf(from, StringComparison.Ordinal);
            Assert.True(s >= 0, $"Magazine: missing {from}");
            var e = magazine.IndexOf(to, s, StringComparison.Ordinal);
            Assert.True(e > s, $"Magazine: missing {to} after {from}");
            return magazine[s..e];
        }
        Assert.Contains("<div class=\"ink-mag-post\">", magazine);
        Assert.Contains("<article class=\"ink-post-grid\">", magazine);
        var magHead = MagBetween("<div class=\"ink-post-head\">", "<div class=\"ink-post-aside\">");
        foreach (var part in new[] { "ink-essay-title", "ink-essay-cover", "_AnswerCapsule" }) Assert.Contains(part, magHead);
        var magAside = MagBetween("<div class=\"ink-post-aside\">", "<div class=\"ink-post-main\">");
        Assert.True(magAside.IndexOf("_KeyFacts", StringComparison.Ordinal) < magAside.IndexOf("ink-post-aside__sticky", StringComparison.Ordinal));
        Assert.Contains("_TableOfContents", magAside[magAside.IndexOf("ink-post-aside__sticky", StringComparison.Ordinal)..]);
        var magMain = MagBetween("<div class=\"ink-post-main\">", "end of the article column");
        foreach (var part in new[] { "_HowTo", "ink-essay-body", "Frequently asked questions", "ink-share" }) Assert.Contains(part, magMain);
        Assert.DoesNotContain("ink-essay-wrap", magazine);
        Assert.DoesNotContain("--measure-wide", magazine);
        Assert.Contains("max-width: var(--container)", Rule(css, ".ink-mag-post"));
        Assert.Contains("columns: 1", Rule(css, ".ink-reading-column .ink-toc__list"));

        // Verdict uses the same column + sidebar grid (owner, 2026-12-13): the image, picks, table and narrative
        // share the article column; "At a glance" and the roundup's "On this page" are in the sidebar.
        var verdict = Read("Blog.Web", "Views", "Blog", "_Post_Verdict.cshtml");
        string VdBetween(string from, string to)
        {
            var s = verdict.IndexOf(from, StringComparison.Ordinal);
            Assert.True(s >= 0, $"Verdict: missing {from}");
            var e = verdict.IndexOf(to, s, StringComparison.Ordinal);
            Assert.True(e > s, $"Verdict: missing {to} after {from}");
            return verdict[s..e];
        }
        Assert.Contains("<div class=\"vd-wrap vd-wrap--sidebar\" id=\"top\">", verdict);
        Assert.Contains("<article class=\"ink-post-grid\" data-reading-body>", verdict);
        var vdHead = VdBetween("<div class=\"ink-post-head\">", "<div class=\"ink-post-aside\">");
        foreach (var part in new[] { "<h1", "Model.FeatureImage", "_AnswerCapsule" }) Assert.Contains(part, vdHead);
        var vdAside = VdBetween("<div class=\"ink-post-aside\">", "<div class=\"ink-post-main\">");
        Assert.True(vdAside.IndexOf("_KeyFacts", StringComparison.Ordinal) < vdAside.IndexOf("ink-post-aside__sticky", StringComparison.Ordinal));
        Assert.Contains("id=\"on-this-page\"", vdAside[vdAside.IndexOf("ink-post-aside__sticky", StringComparison.Ordinal)..]);
        var vdMain = VdBetween("<div class=\"ink-post-main\">", "end of the article column");
        foreach (var part in new[] { "_Roundup_Picks", "_Roundup_Table", "vd-entry-body", "detailed-reviews", "_Roundup_Sources" }) Assert.Contains(part, vdMain);
        Assert.DoesNotContain("max-width:75ch", verdict.Replace("max-width:70ch", ""));
        Assert.Contains("max-width: var(--container)", Rule(css, ".vd-wrap--sidebar"));

    }

    [Fact]
    public void Cms_pages_use_the_same_column_and_sidebar()
    {
        // Owner, 2026-12-13: CMS pages follow the posts. Title and image in the column head, "On this page"
        // (sticky) in the sidebar, the content in the column body with heading anchors from TableOfContents.
        foreach (var layout in new[] { "_Page_Neutral", "_Page_Magazine" })
        {
            var view = Read("Blog.Web", "Views", "Blog", layout + ".cshtml");
            Assert.Contains("TableOfContents.Build(Model.Content)", view);
            Assert.Contains("<article class=\"ink-post-grid\">", view);
            var h = view.IndexOf("<div class=\"ink-post-head\">", StringComparison.Ordinal);
            var a = view.IndexOf("<div class=\"ink-post-aside\">", StringComparison.Ordinal);
            var m = view.IndexOf("<div class=\"ink-post-main\">", StringComparison.Ordinal);
            Assert.True(h >= 0 && a > h && m > a, $"{layout}: head, aside and main are missing or out of order");
            foreach (var part in new[] { "<h1", "Model.FeaturedImageUrl" }) Assert.Contains(part, view[h..a]);
            Assert.Contains("ink-post-aside__sticky", view[a..m]);
            Assert.Contains("_TableOfContents", view[a..m]);
            Assert.Contains("@Html.Raw(toc.Html)", view[m..]);
            Assert.Contains("_CustomFieldDetails", view[m..]);
            Assert.DoesNotContain("@Html.Raw(Model.Content)", view);
        }
        Assert.Contains("<div class=\"ink-mag-post ink-mag-post--page\">", Read("Blog.Web", "Views", "Blog", "_Page_Magazine.cshtml"));
        // py-* utilities on that wrapper lose to the .ink-mag-post padding shorthand, so the spacing lives in the CSS.
        Assert.Contains(".ink-mag-post.ink-mag-post--page { padding-top: var(--sp-8);", Read("Blog.Web", "wwwroot", "css", "inkwell.css"));
    }

    [Fact]
    public void Classic_and_Neutral_home_pages_use_the_post_column_and_sidebar()
    {
        // Owner, 2026-12-13: the home page's list and widgets sit on the post pages' grid (672px column, 300px
        // sidebar on the right, posts first on a phone). The widget stack is no longer pinned: it hid the lower widgets.
        foreach (var layout in new[] { "_Index_Classic", "_Index_Neutral" })
        {
            var view = Read("Blog.Web", "Views", "Blog", layout + ".cshtml");
            var g = view.IndexOf("<div class=\"ink-home-grid\">", StringComparison.Ordinal);
            var a = view.IndexOf("<aside class=\"ink-home-aside\"", StringComparison.Ordinal);
            var m = view.IndexOf("<div class=\"ink-home-main\">", StringComparison.Ordinal);
            Assert.True(g >= 0 && a > g && m > a, $"{layout}: grid, sidebar and list are missing or out of order");
            Assert.DoesNotContain("lg:grid-cols-3", view);
            Assert.DoesNotContain("hc-sticky", view);
        }
        var css = Read("Blog.Web", "wwwroot", "css", "inkwell.css");
        Assert.Contains("grid-template-areas: \"head\" \"main\" \"aside\";", css);
        Assert.Contains("grid-template-areas: \"head aside\" \"main aside\";", css);
        var home = css[css.IndexOf(".ink-home-grid {", StringComparison.Ordinal)..];
        Assert.Contains("--measure-article: 672px;", home[..200]);
        Assert.Contains("minmax(0, var(--measure-article)) minmax(240px, 300px)", home);
    }

    [Fact]
    public void Category_tag_and_search_headers_open_the_article_column()
    {
        // Owner, 2026-12-13: on Classic and Neutral the archive / search header and category trail sit at the top of the
        // article column, beside the sidebar, like a post title. Every other layout keeps them above its listing.
        var index = Read("Blog.Web", "Views", "Blog", "Index.cshtml");
        Assert.Contains("var headInGrid = blogLayout == \"Classic\" || blogLayout == \"Neutral\";", index);
        Assert.Contains("if (headInGrid && hasListingHead) { ViewData[\"ListingHead\"] = listingHead(null); }", index);
        Assert.Contains("@if (!headInGrid)", index);
        var t0 = index.IndexOf("listingHead = @<text>", StringComparison.Ordinal);
        var t1 = index.IndexOf("</text>;", t0, StringComparison.Ordinal);
        Assert.True(t0 >= 0 && t1 > t0, "listing head template not found");
        foreach (var part in new[] { "ink-archive-head", "search-results-heading", "ink-category-trail" })
            Assert.Contains(part, index[t0..t1]);
        foreach (var layout in new[] { "_Index_Classic", "_Index_Neutral" })
        {
            var view = Read("Blog.Web", "Views", "Blog", layout + ".cshtml");
            var g = view.IndexOf("<div class=\"ink-home-grid\">", StringComparison.Ordinal);
            var h = view.IndexOf("<div class=\"ink-home-head\">@listingHead</div>", StringComparison.Ordinal);
            var a = view.IndexOf("<aside class=\"ink-home-aside\"", StringComparison.Ordinal);
            Assert.True(g >= 0 && h > g && a > h, $"{layout}: the listing head must open the grid, before the sidebar");
        }
        var css = Read("Blog.Web", "wwwroot", "css", "inkwell.css");
        Assert.Contains("grid-template-areas: \"head aside\" \"main aside\";", css);
        Assert.Contains(".ink-home-head .ink-category-trail { max-width: none; margin: 0;", css);
    }

    [Fact]
    public void Author_pages_use_the_column_and_sidebar_in_Classic_and_Neutral()
    {
        // Owner, 2026-12-13: on Classic and Neutral the author page is the home page's grid, with the author's header
        // opening the column, their articles under it and the usual widgets in the sidebar. Other layouts keep the
        // single centred column. No hero there: the newest post is not the page's subject.
        var view = Read("Blog.Web", "Views", "Blog", "Author.cshtml");
        Assert.Contains("var inGrid = indexLayout == \"Classic\" || indexLayout == \"Neutral\";", view);
        Assert.Contains("ViewData[\"ListingHead\"] = authorHeader(null);", view);
        Assert.Contains("ViewData[\"ListHeading\"] = $\"Articles by {displayName} ({Model.TotalItems})\";", view);
        Assert.Contains("<partial name=\"_Index_Classic\" model=\"Model\" />", view);
        Assert.Contains("<partial name=\"_Index_Neutral\" model=\"Model\" />", view);
        Assert.Contains("<div class=\"max-w-4xl mx-auto px-4 py-10\">", view);
        var t0 = view.IndexOf("authorHeader = @<text>", StringComparison.Ordinal);
        var t1 = view.IndexOf("</text>;", t0, StringComparison.Ordinal);
        Assert.True(t0 >= 0 && t1 > t0, "author header template not found");
        Assert.Contains("<h1", view[t0..t1]);

        var controller = Read("Blog.Web", "Controllers", "BlogController.cs");
        var a0 = controller.IndexOf("public async Task<IActionResult> Author(", StringComparison.Ordinal);
        var a1 = controller.IndexOf("return View(\"Author\", posts);", a0, StringComparison.Ordinal);
        Assert.Contains("await PopulateListingChromeAsync(ownerId);", controller[a0..a1]);

        foreach (var layout in new[] { "_Index_Classic", "_Index_Neutral" })
        {
            var index = Read("Blog.Web", "Views", "Blog", layout + ".cshtml");
            Assert.Contains("Model.Items.Count >= 4 && ViewData[\"ListingHead\"] is null)", index);
            Assert.Contains("@(ViewData[\"ListHeading\"] as string ?? \"Latest Post\")", index);
        }
    }

    [Fact]
    public void Series_pages_use_the_column_and_sidebar_and_the_sidebar_is_written_once()
    {
        // Owner, 2026-12-13: the series directory and each series page use the listing grid on Classic and Neutral. The
        // Category / Popular Post / Tags boxes live in one partial so the four page types cannot drift apart.
        var sidebar = Read("Blog.Web", "Views", "Blog", "_ListingSidebar.cshtml");
        foreach (var part in new[] { ">Category</h3>", ">Popular Post</h3>", ">Tags</h3>", "ListingQuery.FacetUrl", "ViewData[\"SidebarStyle\"] as string == \"Classic\"" })
            Assert.Contains(part, sidebar);

        foreach (var layout in new[] { "_Index_Classic", "_Index_Neutral" })
        {
            var view = Read("Blog.Web", "Views", "Blog", layout + ".cshtml");
            Assert.Contains("<partial name=\"_ListingSidebar\" />", view);
            Assert.DoesNotContain(">Popular Post</h3>", view);
        }

        foreach (var name in new[] { "Series", "SeriesIndex" })
        {
            var view = Read("Blog.Web", "Views", "Blog", name + ".cshtml");
            Assert.Contains("var inGrid = indexLayout == \"Classic\" || indexLayout == \"Neutral\";", view);
            var g = view.IndexOf("@(inGrid ? \"ink-home-grid\" : \"max-w-4xl mx-auto w-full\")", StringComparison.Ordinal);
            var h = view.IndexOf("ink-home-head", g, StringComparison.Ordinal);
            var a = view.IndexOf("<aside class=\"ink-home-aside\"", h, StringComparison.Ordinal);
            var m = view.IndexOf("@(inGrid ? \"ink-home-main\" : null)", a, StringComparison.Ordinal);
            Assert.True(g >= 0 && h > g && a > h && m > a, $"{name}: grid, head, sidebar and list are missing or out of order");
            Assert.Contains("<partial name=\"_ListingSidebar\" />", view);
            Assert.Contains("ViewData[\"SidebarStyle\"] = indexLayout;", view);
        }

        var controller = Read("Blog.Web", "Controllers", "BlogController.cs");
        foreach (var (action, ret) in new[] { ("SeriesIndex()", "return View(\"SeriesIndex\", series);"), ("Series(string slug)", "return View(\"Series\", series);") })
        {
            var a0 = controller.IndexOf("public async Task<IActionResult> " + action, StringComparison.Ordinal);
            var a1 = controller.IndexOf(ret, a0, StringComparison.Ordinal);
            Assert.True(a0 >= 0 && a1 > a0, action);
            Assert.Contains("await PopulateListingChromeAsync(ownerId);", controller[a0..a1]);
        }
    }

    [Fact]
    public void Not_found_page_uses_the_column_and_sidebar_and_fails_open()
    {
        // Owner, 2026-12-13: on Classic and Neutral the 404 sits in the article column with the listing sidebar. The page
        // already lists the most-read posts, so the sidebar drops its Popular Post box. Loading the sidebar must never
        // break an error page: a failure leaves the plain centred block.
        var view = Read("Blog.Web", "Views", "Error", "NotFound.cshtml");
        Assert.Contains("var inGrid = indexLayout == \"Classic\" || indexLayout == \"Neutral\";", view);
        Assert.Contains("ViewData[\"SidebarHidePopular\"] = true;", view);
        Assert.Contains("<partial name=\"~/Views/Blog/_ListingSidebar.cshtml\" />", view);
        Assert.Contains("<div class=\"ink-home-main\">@notFound(null)</div>", view);
        Assert.Equal(2, view.Split("@notFound(null)").Length - 1);
        foreach (var part in new[] { "<section class=\"ink-404\">", "ink-404__popular", "class=\"ink-404__back\"", "role=\"search\"" })
            Assert.Contains(part, view);

        Assert.Contains("ViewData[\"SidebarHidePopular\"] is not true", Read("Blog.Web", "Views", "Blog", "_ListingSidebar.cshtml"));

        var controller = Read("Blog.Web", "Controllers", "ErrorController.cs");
        foreach (var (code, ret) in new[] { ("case 404:", "return View(\"NotFound\");"), ("case 410:", "return View(\"Gone\");") })
        {
            var c0 = controller.IndexOf(code, StringComparison.Ordinal);
            var c1 = controller.IndexOf(ret, c0, StringComparison.Ordinal);
            Assert.True(c0 >= 0 && c1 > c0, code);
            Assert.Contains("await LoadListingSidebarAsync(userId);", controller[c0..c1]);
        }
        var h0 = controller.IndexOf("private async Task LoadListingSidebarAsync", StringComparison.Ordinal);
        Assert.True(h0 >= 0, "sidebar loader missing");
        Assert.Contains("\"layout-index\"", controller[h0..]);
        Assert.Contains("catch { ViewBag.LayoutIndex = null; }", controller[h0..]);

        var css = Read("Blog.Web", "wwwroot", "css", "inkwell.css");
        Assert.Contains(".ink-home-main .ink-404 { max-width: none; margin: 0; padding: 0; text-align: start; }", css);
        Assert.Contains(".ink-home-main .ink-gone { align-items: flex-start;", css);
    }

    [Fact]
    public void Gone_page_uses_the_column_and_sidebar()
    {
        // Owner, 2026-12-13: the 410 page joins the 404 on the listing grid in Classic and Neutral; its sidebar keeps
        // Popular Post, since the page itself offers nothing to read next.
        var view = Read("Blog.Web", "Views", "Error", "Gone.cshtml");
        Assert.Contains("var inGrid = indexLayout == \"Classic\" || indexLayout == \"Neutral\";", view);
        Assert.Contains("<partial name=\"~/Views/Blog/_ListingSidebar.cshtml\" />", view);
        Assert.DoesNotContain("SidebarHidePopular", view);
        Assert.Contains("<div class=\"ink-home-main\">@gone(null)</div>", view);
        Assert.Equal(2, view.Split("@gone(null)").Length - 1);
        Assert.Contains("<div class=\"ink-gone ", view);
        Assert.Contains("ink-gone__actions", view);
        // The home button's label was unreadable (Desk primary tokens on the reader site): it uses the reader colours.
        Assert.DoesNotContain("bg-primary text-primary-foreground", view);
        Assert.Contains("style=\"background: var(--fg); color: var(--bg); text-decoration: none;\"", view);
        // The figure, heading, text and Search button follow the preset too (they were light on onyx and ink).
        foreach (var desk in new[] { "text-foreground", "text-muted-foreground", "bg-secondary" })
            Assert.DoesNotContain(desk, view);
    }

    [Fact]
    public void Listing_sidebar_uses_the_preset_colours()
    {
        // Owner, 2026-12-13: the sidebar boxes follow dark presets (ink, onyx). The Desk-namespace tokens --muted,
        // --background, --accent and --muted-foreground follow the dark scheme but not a dark preset, so on onyx the
        // boxes stayed cream with white text. The Inkwell tokens follow both.
        var sidebar = Read("Blog.Web", "Views", "Blog", "_ListingSidebar.cshtml");
        foreach (var desk in new[] { "var(--muted)", "var(--background)", "var(--accent)", "var(--muted-foreground)", "var(--foreground)" })
            Assert.DoesNotContain(desk, sidebar);
        Assert.Contains("background: var(--surface); border-color: var(--border); color: var(--fg);", sidebar);
        Assert.Contains("color: var(--fg-meta);", sidebar);
    }

    [Fact]
    public void Classic_navbar_uses_the_preset_colours()
    {
        // Owner, 2026-12-14: the Classic masthead stayed cream on onyx because it used the Desk tokens.
        var nav = Read("Blog.Web", "Views", "Shared", "Components", "Navbar", "Classic.cshtml");
        foreach (var desk in new[] { "var(--muted)", "var(--background)", "var(--muted-foreground)", "var(--foreground)", "var(--primary)" })
            Assert.DoesNotContain(desk, nav);
        Assert.Contains("style=\"background: var(--bg); border-color: var(--fg);\"", nav);
        Assert.Contains("background: var(--rule);", nav);
    }

    [Fact]
    public void Every_navbar_and_footer_uses_the_preset_colours()
    {
        // Owner, 2026-12-14: all headers and footers follow the dark presets. Desk-namespace tokens and the Tailwind
        // classes built on them stay light on ink and onyx, so none may appear in a navbar or footer view.
        var deskVar = new Regex(
            @"var\(--(background|foreground|muted|muted-foreground|primary|primary-foreground|card|card-foreground|accent|accent-foreground|secondary|secondary-foreground|popover|popover-foreground)\)");
        var deskClass = new Regex(
            @"(?<![\w-])(?:[a-z-]+:)*(bg|text|ring|border)-(background|foreground|muted|muted-foreground|primary|primary-foreground|popover|popover-foreground|card|accent|secondary)(/\d+)?(?![\w-])");
        var root = Path.Combine(ListingHeadingSourceTests.RepoRoot(), "Blog.Web", "Views", "Shared", "Components");
        var files = Directory.GetFiles(Path.Combine(root, "Navbar"), "*.cshtml")
            .Concat(Directory.GetFiles(Path.Combine(root, "Footer"), "*.cshtml")).ToList();
        Assert.True(files.Count >= 14);
        // The Magazine masthead and footer are solid bands: dark ink on light presets, a raised dark surface on the
        // dark presets and the dark scheme (inkwell.css --band-bg / --band-fg), never a light band on a dark page.
        foreach (var band in new[] { Path.Combine(root, "Navbar", "Magazine.cshtml"), Path.Combine(root, "Footer", "Magazine.cshtml") })
            Assert.Contains("background: var(--band-bg)", File.ReadAllText(band));
        var css = Read("Blog.Web", "wwwroot", "css", "inkwell.css");
        Assert.Contains("--band-bg: var(--fg);", css);
        Assert.Equal(3, Regex.Matches(css, @"--band-bg:\s+var\(--surface\);").Count);
        foreach (var file in files)
        {
            var text = File.ReadAllText(file);
            Assert.False(deskVar.IsMatch(text), $"{Path.GetFileName(Path.GetDirectoryName(file))}/{Path.GetFileName(file)}: {deskVar.Match(text).Value}");
            Assert.False(deskClass.IsMatch(text), $"{Path.GetFileName(Path.GetDirectoryName(file))}/{Path.GetFileName(file)}: {deskClass.Match(text).Value}");
        }
    }

    [Fact]
    public void Post_page_parts_use_the_preset_colours()
    {
        // Owner, 2026-12-14: post pages follow the dark presets. Every partial a post page renders (comment form and
        // thread, series box, See also, newsletter box, answer blocks, the no-JS reply page, the footer menu) paints
        // from the Inkwell tokens; a Desk token or a Desk-token Tailwind class stays light on ink and onyx.
        var deskVar = new Regex(@"var\(--(background|foreground|muted|muted-foreground|primary|primary-foreground|card|card-foreground|accent|accent-foreground|secondary|secondary-foreground|popover|popover-foreground)\)");
        var deskClass = new Regex(@"(?<![\w-])(?:[a-z-]+:)*(bg|text|ring|border)-(background|foreground|muted|muted-foreground|primary|primary-foreground|popover|popover-foreground|card|accent|secondary)(/\d+)?(?![\w-])");
        foreach (var parts in new[]
        {
            new[] { "Blog", "Post.cshtml" }, new[] { "Blog", "_Post_Neutral.cshtml" }, new[] { "Blog", "_Post_Magazine.cshtml" },
            new[] { "Blog", "_Post_Verdict.cshtml" }, new[] { "Blog", "_CommentThread.cshtml" }, new[] { "Blog", "_SeriesNav.cshtml" },
            new[] { "Blog", "_KeyFacts.cshtml" }, new[] { "Blog", "_HowTo.cshtml" }, new[] { "Blog", "_AnswerCapsule.cshtml" },
            new[] { "Blog", "Respond.cshtml" }, new[] { "Shared", "_SeeAlso.cshtml" }, new[] { "Shared", "_NewsletterSignup.cshtml" },
            new[] { "Shared", "_FooterMenu.cshtml" },
        })
        {
            var text = Read(new[] { "Blog.Web", "Views" }.Concat(parts).ToArray());
            Assert.False(deskVar.IsMatch(text), $"{string.Join("/", parts)}: {deskVar.Match(text).Value}");
            Assert.False(deskClass.IsMatch(text), $"{string.Join("/", parts)}: {deskClass.Match(text).Value}");
        }
    }

    [Fact]
    public void Author_page_and_every_post_card_use_the_preset_colours()
    {
        // Owner, 2026-12-14: author pages follow the dark presets. The page itself (header, pager) and every post card
        // style, which also fill the home, category, tag and search pages, paint from the Inkwell tokens only.
        var deskVar = new Regex(@"var\(--(background|foreground|muted|muted-foreground|primary|primary-foreground|card|card-foreground|accent|accent-foreground|secondary|secondary-foreground|popover|popover-foreground)\)");
        var deskClass = new Regex(@"(?<![\w-])(?:[a-z-]+:)*(bg|text|ring|border|from|to|via)-(background|foreground|muted|muted-foreground|primary|primary-foreground|popover|popover-foreground|card|accent|secondary)(/\d+)?(?![\w-])");
        var files = new List<string[]> { new[] { "Blog", "Author.cshtml" } };
        files.AddRange(new[] { "Classic", "Neutral", "Grid", "Magazine", "Modern", "Minimal", "Verdict" }
            .Select(n => new[] { "Shared", $"_PostCard_{n}.cshtml" }));
        // Every home layout too (the Grid, Modern and Minimal ones painted filters, lists and pagers with Desk tokens).
        var index = Directory.GetFiles(Path.Combine(ListingHeadingSourceTests.RepoRoot(), "Blog.Web", "Views", "Blog"), "_Index_*.cshtml");
        Assert.True(index.Length >= 20, "home layouts not found");
        files.AddRange(index.Select(p => new[] { "Blog", Path.GetFileName(p) }));
        // And the series list and series pages.
        files.Add(new[] { "Blog", "Series.cshtml" });
        files.Add(new[] { "Blog", "SeriesIndex.cshtml" });
        foreach (var parts in files)
        {
            var text = Read(new[] { "Blog.Web", "Views" }.Concat(parts).ToArray());
            // Text is never painted in the border colour (the Minimal year was, about 1.2:1 in every preset).
            Assert.False(Regex.IsMatch(text, @"<time[^>]*style=""[^""]*(?<!-)color:\s*var\(--border\)"),
                $"{string.Join("/", parts)}: text in the border colour");
            Assert.False(deskVar.IsMatch(text), $"{string.Join("/", parts)}: {deskVar.Match(text).Value}");
            Assert.False(deskClass.IsMatch(text), $"{string.Join("/", parts)}: {deskClass.Match(text).Value}");
        }
    }

    [Fact]
    public void Layout_styles_outrank_the_site_wide_heading_and_link_rules()
    {
        // Found by the browser contrast sweep of all 20 home layouts (2026-12-14), all in v1.1.0 as released:
        // Bento's white tile titles lost to ".inkwell-root h2" (dark, heading-sized text on the photos, labels pushed
        // out of the small tiles); the Magazine "Subscribe" button lost its cream text to ".inkwell-root a" (blue on
        // black); the Magazine "Clear" link used the fixed brand accent (2.2:1 on dark pages).
        var bento = Read("Blog.Web", "Views", "Blog", "_Index_Bento.cshtml");
        foreach (var c in new[] { "bento-title-lg", "bento-title-sm", "bento-title-xs", "bento-eyebrow" })
        {
            Assert.Contains($".inkwell-root .{c}", bento);
            Assert.DoesNotMatch(new Regex($@"(?m)^\s*\.{c}\s*\{{"), bento);
        }
        Assert.Contains("-webkit-line-clamp:3", bento);

        var css = Read("Blog.Web", "wwwroot", "css", "inkwell.css");
        Assert.Contains("color: var(--ink-cream)", Rule(css, ".inkwell-root .ink-btn"));
        Assert.Contains("color: var(--fg)", Rule(css, ".inkwell-root .ink-btn-ghost"));

        var magazine = Read("Blog.Web", "Views", "Blog", "_Index_Magazine.cshtml");
        Assert.DoesNotContain("color:var(--ink-accent)", magazine);
    }

    [Fact]
    public void Logo_sits_on_a_light_plate_wherever_the_header_is_dark()
    {
        // Owner, 2026-12-14: uploaded logos are usually dark artwork on a transparent background and vanished on
        // Ink, Onyx, the dark scheme and the Magazine bar. Every navbar's logo carries .ink-logo; the plate is
        // transparent by default and light only where the header is dark.
        foreach (var n in new[] { "Classic", "Default", "Feed", "Grid", "Magazine", "Minimal", "Modern", "Neutral" })
        {
            var view = Read("Blog.Web", "Views", "Shared", "Components", "Navbar", n + ".cshtml");
            Assert.Matches(new Regex(@"<img src=""@Model\.SiteLogoUrl""[^>]*class=""ink-logo[ ""]"), view);
            if (n == "Magazine") Assert.Contains("ink-logo--band", view);
        }
        var css = Read("Blog.Web", "wwwroot", "css", "inkwell.css");
        Assert.Contains("--logo-plate: transparent;", css);
        Assert.Contains("--logo-plate-pad: 0;", css);
        var plate = Rule(css, ".inkwell-root .ink-logo");
        Assert.Contains("background: var(--logo-plate)", plate);
        Assert.Contains("padding: var(--logo-plate-pad)", plate);
        Assert.Contains("--logo-plate: var(--logo-plate-on)", Rule(css, ".inkwell-root .ink-logo--band"));
        // Ink/Onyx rule plus the two dark-scheme blocks turn the plate on.
        Assert.Equal(3, Regex.Matches(css, @"--band-fg:\s+var\(--fg\);\s+--logo-plate: var\(--logo-plate-on\);").Count);
    }

    [Fact]
    public void Cms_pages_and_shared_content_styles_use_the_preset_colours()
    {
        // Owner, 2026-12-14: CMS pages follow the dark presets. Their views and the legacy content stylesheet (post and
        // page tables, blockquotes, builder hero/button/quote, pager; reader pages only) may not name a Desk token,
        // not even as the first choice with a fallback: on ink and onyx those stay light (table cells were dark text
        // on the dark page). Reversed blocks (table head, hero, call to action) use the band tokens.
        var desk = new Regex(@"var\(--(background|foreground|muted|muted-foreground|primary|primary-foreground|card|card-foreground|accent|accent-foreground|secondary|secondary-foreground|popover|input|ring)\b");
        foreach (var parts in new[]
        {
            new[] { "Views", "Blog", "Page.cshtml" }, new[] { "Views", "Blog", "_Page_Neutral.cshtml" },
            new[] { "Views", "Blog", "_Page_Magazine.cshtml" }, new[] { "wwwroot", "css", "neutral-blog.css" },
        })
        {
            var text = Read(new[] { "Blog.Web" }.Concat(parts).ToArray());
            Assert.False(desk.IsMatch(text), $"{string.Join("/", parts)}: {desk.Match(text).Value}");
        }
        var legacy = Read("Blog.Web", "wwwroot", "css", "neutral-blog.css");
        Assert.Equal(2, Regex.Matches(legacy, @"background: var\(--band-bg\);\s+color: var\(--band-fg\);").Count);
        Assert.Contains("linear-gradient(135deg, var(--band-bg)", legacy);
        var sections = Read("Blog.Web", "wwwroot", "css", "inkwell-sections.css");
        // Builder blocks write their colours inline into the saved HTML. New blocks put the preset token first; blocks
        // saved earlier with a bare Desk token are mapped to the preset on reader pages.
        var builder = Read("Blog.Web", "wwwroot", "js", "inkwell-builder.js");
        Assert.DoesNotContain("color:var(--foreground);", builder);
        Assert.DoesNotContain("'var(--primary)'", builder);
        Assert.Contains("'var(--fg, var(--primary))'", builder);
        Assert.Contains(".inkwell-root [style*=\"--foreground)\"] { color: var(--fg) !important; }", legacy);
        Assert.Contains(".inkwell-root .comp-button a[style*=\"--primary)\"]", legacy);
        // inkwell-sections.css also styles the Desk canvas, so it keeps its Desk fallbacks; the band token comes first.
        Assert.Matches(@"\.sec-cta \{\s+background: var\(--band-bg, var\(--fg, var\(--foreground\)\)\);\s+color: var\(--band-fg, var\(--bg, var\(--background\)\)\);", sections);
    }

    [Fact]
    public void Roundup_buttons_beat_the_link_rule_and_read_on_dark_pages()
    {
        // Found 2026-12-14: ".inkwell-root a" (0,1,1) beat a bare ".vd-cta" (0,1,0), so "Read review" and "Visit ..."
        // had --link text on a --link button in every preset. And a fixed white label vanished on a light --link
        // (ink, onyx, dark scheme). The rules are scoped under .inkwell-root and the label takes the page colour.
        var css = Read("Blog.Web", "wwwroot", "css", "inkwell.css");
        Assert.Contains(".inkwell-root .vd-cta {", css);
        Assert.Contains(".inkwell-root .vd-cta:hover {", css);
        Assert.Contains(".inkwell-root .vd-cta--ghost {", css);
        Assert.DoesNotMatch(@"(?m)^\.vd-cta(--ghost)?(:hover)?\s*\{", css);
        Assert.Contains("--vd-cta-fg:     var(--bg);", css);
        // The dark scheme uses the dark presets' lighter pros/cons and badge hues (three places: presets + two blocks).
        Assert.Equal(3, Regex.Matches(css, @"--vd-con:\s+#F87171;").Count);
    }

    [Fact]
    public void Roundup_badge_and_pros_colours_reach_4_5_to_1_on_the_light_presets()
    {
        // 2026-12-14: amber-700 badges and method numbers and the green-700 Pros heading measured 3.4-4.4:1 on the
        // tinted light presets (folio worst). One shade darker clears 4.5:1 on every light preset, measured on dev.
        var css = Read("Blog.Web", "wwwroot", "css", "inkwell.css");
        Assert.Matches(@"--vd-badge:\s+#92400E;", css);
        Assert.Matches(@"--vd-pro:\s+#166534;", css);
        Assert.DoesNotContain("#B45309;", css);
        Assert.DoesNotMatch(@"--vd-pro:\s+#15803D;", css);
    }

    [Fact]
    public void Home_hero_post_cards_and_back_to_top_use_the_preset_colours()
    {
        // Owner, 2026-12-14: on onyx the Classic/Neutral hero card, the post cards' Read More buttons and the
        // back-to-top button showed white text on cream, for the same reason as the sidebar above.
        var desk = new[] { "var(--muted)", "var(--background)", "var(--muted-foreground)", "var(--foreground)" };
        foreach (var file in new[]
        {
            Read("Blog.Web", "Views", "Blog", "_Index_Classic.cshtml"),
            Read("Blog.Web", "Views", "Blog", "_Index_Neutral.cshtml"),
            Read("Blog.Web", "Views", "Shared", "_PostCard_Classic.cshtml"),
            Read("Blog.Web", "Views", "Shared", "_PostCard_Neutral.cshtml"),
        })
        {
            foreach (var token in desk) Assert.DoesNotContain(token, file);
            Assert.Contains("background: var(--surface); border-color: var(--border); color: var(--fg);\">Read More", file);
        }
        var layout = Read("Blog.Web", "Views", "Shared", "_PublicLayout.cshtml");
        Assert.Contains("id=\"backToTop\" class=\"back-top fixed py-2 px-3 border border-dashed end-4 bottom-4\" style=\"background: var(--surface); border-color: var(--border); color: var(--fg-meta);\"", layout);
    }

    [Fact]
    public void Cms_pages_follow_the_page_layout_setting()
    {
        // Until 2026-12-13 the page branch returned before ViewBag.LayoutPage was set, so Page.cshtml always fell back
        // to Neutral and _Page_Magazine never rendered, whatever Admin → Theme said.
        var controller = Read("Blog.Web", "Controllers", "BlogController.cs");
        var start = controller.IndexOf("if (page != null)", StringComparison.Ordinal);
        var end = controller.IndexOf("return View(\"Page\", page);", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, "page branch not found");
        var branch = controller[start..end];
        Assert.Contains("\"layout-page\"", branch);
        Assert.Contains("ViewBag.LayoutPage", branch);
        Assert.Contains("catch { ViewBag.LayoutPage = \"Neutral\"; }", branch);
        Assert.Contains("blogLayout == \"Magazine\"", Read("Blog.Web", "Views", "Blog", "Page.cshtml"));
    }

    [Fact]
    public void Key_fact_labels_take_at_most_a_third_and_stack_on_phones()
    {
        // In the 640px reading column, "auto 1fr" let one long label take half the box and squeeze every value.
        var view = Read("Blog.Web", "Views", "Blog", "_KeyFacts.cshtml");
        Assert.Contains("<dl class=\"ink-keyfacts__list\">", view);
        Assert.DoesNotContain("grid-template-columns:auto 1fr", view);

        var css = Read("Blog.Web", "wwwroot", "css", "inkwell.css");
        Assert.Contains("fit-content(34%)", Rule(css, ".ink-keyfacts__list"));
        Assert.Matches(@"@media \(max-width: 480px\) \{\s*\.ink-keyfacts__list \{ grid-template-columns: minmax\(0, 1fr\)", css);
    }

    [Fact]
    public void The_frame_is_reachable_by_keyboard_and_the_hint_shows_only_on_overflow()
    {
        var view = Read("Blog.Web", "Views", "Blog", "Post.cshtml");
        Assert.Contains("wrap.setAttribute('tabindex', '0')", view);
        Assert.Contains("wrap.setAttribute('role', 'region')", view);
        Assert.Contains("aria-label", view);
        Assert.Contains("scrollWidth > f.wrap.clientWidth", view);
        // Verdict roundups: only the narrative is enhanced; the layout styles its own comparison table.
        Assert.Contains("querySelector('.ink-essay-body, .post-prose, .vd-entry-body')", view);
        Assert.Contains("table:not(.blog-table):not(.vd-table)", view);
        Assert.DoesNotContain("querySelector('.ink-essay-body, .post-prose, [data-reading-body]')", view);

        var css = Read("Blog.Web", "wwwroot", "css", "neutral-blog.css");
        Assert.Contains("display: none", Rule(css, ".blog-table-hint"));
        Assert.Contains(".blog-table-hint.is-visible", css);
        Assert.Contains(".blog-table-wrap:focus-visible", css);
    }
}

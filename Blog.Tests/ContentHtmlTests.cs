using Blog.Core.Services;
using Xunit;

namespace Blog.Tests;

/// <summary>
/// What a writer who is not an administrator may put in a post or page body, and what is taken out.
/// The attack strings are the usual ways script is smuggled past a filter that reads HTML as text;
/// they are here because the body is parsed the way a browser parses it, so each must come out inert.
/// </summary>
public class ContentHtmlTests
{
    [Theory]
    [InlineData("<p>Hi</p><script>alert(1)</script>")]
    [InlineData("<img src=x onerror=alert(1)>")]
    [InlineData("<img src=\"x\" OnErRoR = \"alert(1)\">")]
    [InlineData("<svg onload=alert(1)><circle r=1 /></svg>")]
    [InlineData("<svg><script>alert(1)</script></svg>")]
    [InlineData("<math><mtext><script>alert(1)</script></mtext></math>")]
    [InlineData("<a href=\"javascript:alert(1)\">x</a>")]
    [InlineData("<a href=\"JaVaScRiPt:alert(1)\">x</a>")]
    [InlineData("<a href=\"jav&#x09;ascript:alert(1)\">x</a>")]
    [InlineData("<a href=\"&#106;avascript:alert(1)\">x</a>")]
    [InlineData("<a href=\" javascript:alert(1)\">x</a>")]
    [InlineData("<a href=\"vbscript:msgbox(1)\">x</a>")]
    [InlineData("<a href=\"data:text/html,<script>alert(1)</script>\">x</a>")]
    [InlineData("<iframe srcdoc=\"<script>alert(1)</script>\"></iframe>")]
    [InlineData("<iframe src=\"javascript:alert(1)\"></iframe>")]
    [InlineData("<iframe src=\"http://example.com/\"></iframe>")]
    [InlineData("<object data=\"x.swf\"></object><embed src=\"x.swf\">")]
    [InlineData("<form action=\"https://evil.example\"><input name=password><button>Sign in</button></form>")]
    [InlineData("<link rel=stylesheet href=\"https://evil.example/x.css\"><style>body{display:none}</style>")]
    [InlineData("<meta http-equiv=\"refresh\" content=\"0;url=https://evil.example\"><base href=\"https://evil.example/\">")]
    [InlineData("<div style=\"background:url(javascript:alert(1))\">x</div>")]
    [InlineData("<div style=\"position:fixed;top:0;left:0;width:100%;height:100%;z-index:9999\">Sign in again</div>")]
    [InlineData("<details open ontoggle=alert(1)><summary>x</summary></details>")]
    [InlineData("<video><source onerror=alert(1) src=x></video>")]
    [InlineData("<body onload=alert(1)><p>x</p>")]
    [InlineData("<p>x</p><!--><script>alert(1)</script>-->")]
    // The page's own scripts act on these attributes, so they are a second way to run code.
    [InlineData("<div x-data x-init=\"alert(1)\">x</div>")]
    [InlineData("<div x-data @click=\"alert(1)\">x</div>")]
    [InlineData("<div hx-get=\"/admin/users\" hx-trigger=\"load\">x</div>")]
    [InlineData("<div data-hx-get=\"/admin/users\" data-hx-trigger=\"load\">x</div>")]
    [InlineData("<img name=\"getElementById\" src=\"x\"><a id=\"__proto__ x\">y</a>")]
    public void Nothing_that_runs_or_misleads_survives(string hostile)
    {
        var clean = ContentHtml.Clean(hostile).ToLowerInvariant();
        foreach (var bad in new[] { "<script", "onerror", "onload", "ontoggle", "javascript:", "vbscript:", "data:text", "srcdoc", "<object", "<embed",
                                    "<form", "<input", "<button", "<link", "<style", "<meta", "<base", "<svg", "<math", "x-init", "x-data", "@click", "hx-get", "hx-trigger",
                                    "alert(1)", "evil.example", "position", "z-index", "name=", "__proto__", "http://example.com" })
            Assert.DoesNotContain(bad, clean);
    }

    [Theory]
    [InlineData("<p>Hi</p><script>alert(1)</script>")]
    [InlineData("<img src=x onerror=alert(1)>")]
    [InlineData("<a href=\"javascript:alert(1)\">x</a>")]
    [InlineData("<div x-data x-init=\"alert(1)\">x</div>")]
    [InlineData("<iframe src=\"http://example.com/\"></iframe>")]
    [InlineData("<div style=\"position:fixed\">x</div>")]
    public void The_writer_can_be_told_that_something_was_taken_out(string hostile)
    {
        ContentHtml.Clean(hostile, out var removed);
        Assert.True(removed);
    }

    [Theory]
    [InlineData("<h2 id=\"pricing\">Pricing</h2><p>From <strong>$10</strong> a month, <em>billed yearly</em>.</p>")]
    [InlineData("<p>See <a href=\"https://example.org/docs\" title=\"Docs\">the documentation</a> or <a href=\"/contact\">write to us</a>, <a href=\"mailto:hello@example.org\">by mail</a>.</p>")]
    [InlineData("<figure><img src=\"/uploads/2026/11/a.webp\" alt=\"A lens\" width=\"1200\" height=\"630\" loading=\"lazy\" srcset=\"/uploads/2026/11/a-480.webp 480w\" sizes=\"100vw\"><figcaption>A lens</figcaption></figure>")]
    [InlineData("<table><thead><tr><th scope=\"col\">Plan</th><th scope=\"col\">Price</th></tr></thead><tbody><tr><td>Basic</td><td>$10</td></tr></tbody></table>")]
    [InlineData("<pre><code class=\"language-csharp\">var x = 1 &lt; 2;</code></pre><blockquote><p>Quoted.</p></blockquote>")]
    [InlineData("<ul><li>One</li><li>Two</li></ul><ol start=\"3\"><li>Three</li></ol><hr><p>Line<br>break</p>")]
    [InlineData("<p style=\"text-align:center\"><span style=\"color:#8c2a1f\">Centred, coloured</span></p>")]
    [InlineData("<p>Footnote<sup id=\"fnref:1\"><a href=\"#fn:1\">1</a></sup></p><div class=\"footnotes\"><ol><li id=\"fn:1\"><p>The note.</p></li></ol></div>")]
    [InlineData("<details><summary>More</summary><p>Hidden text.</p></details><p><mark>Marked</mark> on <time datetime=\"2026-11-29\">29 November</time>.</p>")]
    [InlineData("<video controls poster=\"/uploads/p.webp\" width=\"640\"><source src=\"/uploads/v.mp4\" type=\"video/mp4\"></video>")]
    public void What_a_writer_actually_writes_is_left_alone(string honest)
    {
        var clean = ContentHtml.Clean(honest, out var removed);
        Assert.False(removed, "Cleaning removed something from ordinary content: " + clean);
        // Every element and every visible word is still there.
        foreach (System.Text.RegularExpressions.Match tag in System.Text.RegularExpressions.Regex.Matches(honest, @"<([a-z0-9]+)"))
            Assert.Contains("<" + tag.Groups[1].Value, clean);
        Assert.Equal(Text(honest), Text(clean));
    }

    [Fact]
    public void A_tag_hidden_inside_another_tag_comes_out_as_plain_text()
    {
        // The trick that beats a filter which deletes "<script>" once: the pieces close up into a new one. Parsed as a
        // browser parses it there is no script element at all, only letters, and letters are shown as letters.
        var clean = ContentHtml.Clean("<p>Hi</p><scr<script>ipt>alert(1)</scr</script>ipt>");
        Assert.StartsWith("<p>Hi</p>", clean);
        Assert.DoesNotContain("<", clean["<p>Hi</p>".Length..]);   // no element of any kind after the paragraph
        Assert.DoesNotContain("script", clean, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void An_embedded_player_is_kept_from_https_only_and_boxed_in()
    {
        var clean = ContentHtml.Clean("<iframe class=\"ql-video\" src=\"https://www.youtube.com/embed/abc\" allowfullscreen=\"true\" frameborder=\"0\" allow=\"camera; microphone\" onload=\"alert(1)\"></iframe>");
        Assert.Contains("src=\"https://www.youtube.com/embed/abc\"", clean);
        Assert.Contains("class=\"ql-video\"", clean);
        Assert.Contains("sandbox=\"allow-scripts allow-same-origin allow-presentation allow-popups\"", clean);
        Assert.Contains("referrerpolicy=\"strict-origin-when-cross-origin\"", clean);
        Assert.DoesNotContain("camera", clean);
        Assert.DoesNotContain("onload", clean);
    }

    [Fact]
    public void A_link_that_opens_a_new_tab_gets_noopener_and_keeps_what_it_had()
    {
        var clean = ContentHtml.Clean("<a href=\"https://example.org\" target=\"_blank\" rel=\"nofollow\">x</a>");
        Assert.Contains("target=\"_blank\"", clean);
        Assert.Contains("nofollow", clean);
        Assert.Contains("noopener", clean);
    }

    [Fact]
    public void Empty_stays_empty_and_text_survives_the_removal_of_its_wrapper()
    {
        Assert.Equal("", ContentHtml.Clean(null));
        Assert.Equal("", ContentHtml.Clean(""));
        Assert.Contains("Keep this sentence.", ContentHtml.Clean("<form><p>Keep this sentence.</p></form>"));
    }

    private static string Text(string html) =>
        System.Text.RegularExpressions.Regex.Replace(System.Net.WebUtility.HtmlDecode(System.Text.RegularExpressions.Regex.Replace(html, "<[^>]+>", " ")), @"\s+", " ").Trim();

    [Fact]
    public void It_is_safe_to_use_from_many_threads_at_once()
    {
        Parallel.For(0, 200, i =>
        {
            // Odd calls carry something to remove and even ones do not; each must hear only about its own.
            var hostile = i % 2 == 1;
            var clean = ContentHtml.Clean($"<p id=\"p{i}\">Paragraph {i}</p>" + (hostile ? $"<script>alert({i})</script>" : ""), out var removed);
            Assert.Equal($"<p id=\"p{i}\">Paragraph {i}</p>", clean);
            Assert.Equal(hostile, removed);
        });
    }
}

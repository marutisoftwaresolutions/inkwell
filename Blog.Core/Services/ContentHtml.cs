using System.Text.RegularExpressions;
using AngleSharp.Dom;
using Ganss.Xss;

namespace Blog.Core.Services;

/// <summary>
/// Makes the HTML of a post or page safe to show to other people, for writers who are not
/// administrators. Post and page bodies are shown as written, so until 2026-11-29 an Author or
/// Contributor could save a script (or an attribute that runs one) and have it run in the browser of
/// whoever opened the post, an administrator included; from there it could act as that administrator.
///
/// This is an allow-list applied by a real HTML parser (the HtmlSanitizer library), not a pattern
/// filter: the body is parsed the way a browser parses it and only elements, attributes, URL schemes
/// and CSS properties on the list survive. Everything a writer's editor produces is on it: text
/// structure, links, pictures, tables, code, figures, video and audio, and an embedded player from an
/// <c>https</c> address. What is removed: scripts, event-handler attributes, <c>javascript:</c> and
/// other active URLs, forms, style sheets, objects, and every attribute the page's own scripts act on
/// (<c>x-…</c>, <c>hx-…</c>, <c>data-…</c>), which would otherwise be a second way to run code.
///
/// An administrator's HTML is left exactly as written: they can already add code to every page under
/// Settings. Pure; safe to call from many threads.
/// </summary>
public static partial class ContentHtml
{
    private static readonly HtmlSanitizer Sanitizer = Build();

    // Set by the sanitiser's "removing" events while a call is in progress. The library reports removals
    // through events on the one shared instance; a call runs start to finish on its own thread, so a
    // per-thread flag tells this call's removals from another's.
    [ThreadStatic] private static bool _removed;

    /// <summary>The body with everything outside the allow-list removed. Null and empty come back as empty.</summary>
    public static string Clean(string? html) => Clean(html, out _);

    /// <summary>
    /// As <see cref="Clean(string?)"/>, and says whether an element, attribute, style or comment was taken out,
    /// so the writer can be told. A harmless rewrite (a colour written another way) does not count.
    /// </summary>
    public static string Clean(string? html, out bool removed)
    {
        removed = false;
        if (string.IsNullOrWhiteSpace(html)) return html ?? string.Empty;
        _removed = false;
        var clean = Sanitizer.Sanitize(html);
        removed = _removed;
        _removed = false;
        return clean;
    }

    private static HtmlSanitizer Build()
    {
        var s = new HtmlSanitizer();

        // The words inside a removed wrapper are kept (a paragraph inside a form is still a paragraph); what is
        // inside these is code or markup that is not text, so it goes with them.
        s.KeepChildNodes = true;
        s.RemovingTag += (_, e) =>
        {
            _removed = true;
            if (e.Tag.LocalName is "script" or "style" or "template" or "noscript" or "object" or "embed" or "iframe" or "svg" or "math" or "select" or "textarea" or "title" or "head")
                e.Tag.InnerHtml = string.Empty;
        };
        s.RemovingAttribute += (_, _) => _removed = true;
        s.RemovingStyle += (_, _) => _removed = true;
        s.RemovingAtRule += (_, _) => _removed = true;
        s.RemovingComment += (_, _) => _removed = true;
        s.RemovingCssClass += (_, _) => _removed = true;

        // Forms and their controls can be dressed up as the site's own sign-in; a post has no use for them.
        foreach (var tag in new[] { "form", "input", "button", "textarea", "select", "option", "optgroup", "fieldset", "legend", "label", "datalist", "output", "meter", "progress", "menu", "dialog" })
            s.AllowedTags.Remove(tag);
        // Embedded players (the editor's video button), kept to https addresses below.
        s.AllowedTags.Add("iframe");
        foreach (var tag in new[] { "figure", "figcaption", "picture", "source", "video", "audio", "track", "details", "summary", "mark", "time", "section", "article", "aside", "header", "footer", "nav", "main", "wbr" })
            s.AllowedTags.Add(tag);

        // "name" lets an element stand in for a property of the page that scripts read; nothing in a post needs it.
        s.AllowedAttributes.Remove("name");
        foreach (var attribute in new[] { "id", "class", "loading", "decoding", "srcset", "sizes", "allowfullscreen", "frameborder", "controls", "poster", "preload", "muted", "loop", "playsinline", "open", "datetime", "rel", "target", "start", "reversed", "scope", "kind", "srclang", "default", "media", "type", "title", "alt", "width", "height", "lang", "dir" })
            s.AllowedAttributes.Add(attribute);
        s.AllowDataAttributes = false;

        s.AllowedSchemes.Clear();
        foreach (var scheme in new[] { "http", "https", "mailto", "tel" }) s.AllowedSchemes.Add(scheme);

        // Styling that can cover the page or lift an element out of the article is not a writer's to set.
        foreach (var property in new[] { "position", "z-index", "top", "right", "bottom", "left", "inset", "content", "behavior", "-moz-binding", "pointer-events" })
            s.AllowedCssProperties.Remove(property);

        s.PostProcessNode += (_, e) =>
        {
            if (e.Node is not IElement element) return;

            // An embedded page: https only, never an inline document, and no say over the permissions it is given.
            if (element.LocalName == "iframe")
            {
                var src = element.GetAttribute("src") ?? "";
                if (!src.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) { _removed = true; element.Remove(); return; }
                foreach (var attribute in element.Attributes.Select(a => a.Name).ToList())
                    if (attribute is not ("src" or "width" or "height" or "title" or "class" or "allowfullscreen" or "frameborder" or "loading"))
                    {
                        _removed = true;
                        element.RemoveAttribute(attribute);
                    }
                element.SetAttribute("referrerpolicy", "strict-origin-when-cross-origin");
                element.SetAttribute("sandbox", "allow-scripts allow-same-origin allow-presentation allow-popups");
                return;
            }

            // An id is for in-page links (footnotes, a writer's own anchors). Plain names only, so it cannot be
            // made to look like something a script on the page goes looking for.
            if (element.GetAttribute("id") is { } id && !SafeId().IsMatch(id)) { _removed = true; element.RemoveAttribute("id"); }

            // A link that opens a new tab never hands the new page a handle on this one.
            if (element.LocalName == "a" && string.Equals(element.GetAttribute("target"), "_blank", StringComparison.OrdinalIgnoreCase))
            {
                var rel = (element.GetAttribute("rel") ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);
                rel.Add("noopener");
                element.SetAttribute("rel", string.Join(' ', rel));
            }
        };
        return s;
    }

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9_:\-.]{0,63}$")] private static partial Regex SafeId();
}

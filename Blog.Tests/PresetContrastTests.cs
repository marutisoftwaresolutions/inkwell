using System.Globalization;
using System.Text.RegularExpressions;
using Xunit;

namespace Blog.Tests;

/// <summary>
/// Reading text and links meet 4.5:1 against the page in every reader preset. The Foxglove preset
/// shipped with links at 3.8:1 and nothing measured it; this reads the preset blocks in inkwell.css
/// and works the ratio out, so a new preset or a retuned colour is checked the day it is written.
/// </summary>
public class PresetContrastTests
{
    // Every token text is drawn in, small text included: dates and bylines (--fg-meta) and captions and
    // counts (--fg-muted) are held to the same 4.5:1 as body text (owner decision 2026-11-29; before that
    // thirteen presets were between 2.6 and 4.4 on them).
    private static readonly string[] TextTokens = { "--fg", "--fg-body", "--fg-meta", "--fg-muted", "--link", "--link-hover" };

    private const string DarkScheme = "(dark scheme)";

    public static IEnumerable<object[]> Presets()
    {
        yield return new object[] { "cream" };   // the :root default
        yield return new object[] { DarkScheme };   // what every light preset becomes when the reader's scheme is dark
        foreach (Match m in PresetBlock.Matches(Css())) yield return new object[] { m.Groups[1].Value };
    }

    [Theory]
    [MemberData(nameof(Presets))]
    public void Text_and_links_reach_4_5_to_1_on_the_page_background(string preset)
    {
        var css = Css();
        var root = Declarations(Regex.Match(css, @":root\s*\{([\s\S]*?)\n\}").Groups[1].Value);
        var own = preset switch
        {
            "cream" => new Dictionary<string, string>(),
            DarkScheme => Declarations(Regex.Match(css, @"html\[data-theme=""dark""\] body\.inkwell-root[^{]*\{([^}]*)\}").Groups[1].Value),
            _ => Declarations(PresetBlock.Matches(css).First(m => m.Groups[1].Value == preset).Groups[2].Value),
        };
        if (preset != "cream") Assert.True(own.ContainsKey("--bg"), preset + ": its colour block was not found in inkwell.css.");

        // The page and the two shaded backgrounds cards, asides and code blocks sit on.
        foreach (var surface in new[] { "--bg", "--surface", "--surface-2" })
        {
            var background = Resolve(surface, own, root);
            foreach (var token in TextTokens)
            {
                var colour = Resolve(token, own, root);
                var ratio = Ratio(colour, background);
                Assert.True(ratio >= 4.5, $"{preset}: {token} {colour} on {surface} {background} is {ratio:0.00}:1; the design standard requires 4.5:1.");
            }
        }
    }

    [Fact]
    public void The_dark_scheme_is_written_twice_and_both_copies_are_the_same()
    {
        // Plain CSS cannot share one rule between "the reader's system is dark" (a media query) and
        // "this site is always dark" (an attribute), so the colours are written out twice. Only one copy
        // is measured above; this holds the other to it, so a colour changed in one place cannot be
        // missed in the other.
        var css = Css();
        var always = Regex.Match(css, @"\nhtml\[data-theme=""dark""\] body\.inkwell-root[^{]*\{([^}]*)\}");
        var system = Regex.Match(css, @"@media \(prefers-color-scheme: dark\) \{\s*html:not\(\[data-theme=""light""\]\) body\.inkwell-root[^{]*\{([^}]*)\}");
        Assert.True(always.Success && system.Success, "One of the two dark-scheme blocks was not found in inkwell.css.");

        var a = Declarations(always.Groups[1].Value);
        var s = Declarations(system.Groups[1].Value);
        Assert.True(a.Count >= 10, "The dark scheme defines fewer colours than expected.");
        Assert.Equal(a.OrderBy(kv => kv.Key).Select(kv => kv.Key + ": " + kv.Value.ToUpperInvariant()),
                     s.OrderBy(kv => kv.Key).Select(kv => kv.Key + ": " + kv.Value.ToUpperInvariant()));

        // Both leave the two presets that are already dark alone (design standard).
        foreach (var block in new[] { always.Value, system.Value })
            Assert.Contains(@":not([data-preset=""ink""]):not([data-preset=""onyx""])", block);
    }

    [Fact]
    public void Every_preset_the_theme_screen_offers_is_measured()
    {
        var controller = File.ReadAllText(Path.Combine(ListingHeadingSourceTests.RepoRoot(), "Blog.Web", "Controllers", "ThemeSettingsController.cs"));
        var line = controller.Split('\n').Single(l => l.Contains("var validPresets"));
        var offered = Regex.Matches(line, "\"([a-z]+)\"").Select(m => m.Groups[1].Value).ToList();
        var measured = Presets().Select(p => (string)p[0]).ToHashSet();
        Assert.True(offered.Count >= 16);
        foreach (var name in offered) Assert.Contains(name, measured);
    }

    [Fact]
    public void The_ratio_is_the_standard_one()
    {
        Assert.Equal(21.0, Ratio("#000000", "#FFFFFF"), 2);
        Assert.Equal(1.0, Ratio("#FCF6EB", "#FCF6EB"), 2);
        Assert.Equal(3.78, Ratio("#C4632B", "#FCF6EB"), 2);   // what Foxglove links were
    }

    private static readonly Regex PresetBlock = new(@"^\[data-preset=""([a-z]+)""\]\s*\{([^}]*)\}", RegexOptions.Multiline);

    private static string Css() =>
        File.ReadAllText(Path.Combine(ListingHeadingSourceTests.RepoRoot(), "Blog.Web", "wwwroot", "css", "inkwell.css"));

    private static Dictionary<string, string> Declarations(string block) =>
        Regex.Matches(Regex.Replace(block, @"/\*[\s\S]*?\*/", ""), @"(--[a-z0-9-]+)\s*:\s*([^;]+);")
             .GroupBy(m => m.Groups[1].Value)
             .ToDictionary(g => g.Key, g => g.Last().Groups[2].Value.Trim());

    private static string Resolve(string token, Dictionary<string, string> own, Dictionary<string, string> root)
    {
        var value = own.TryGetValue(token, out var v) ? v : root[token];
        for (var i = 0; i < 6 && value.StartsWith("var(", StringComparison.Ordinal); i++)
        {
            var name = value[4..^1].Trim();
            value = own.TryGetValue(name, out var o) ? o : root[name];
        }
        Assert.Matches("^#[0-9A-Fa-f]{6}$", value);
        return value;
    }

    private static double Ratio(string a, string b)
    {
        double x = Luminance(a), y = Luminance(b);
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
    }

    private static double Luminance(string hex)
    {
        double Channel(int at)
        {
            var c = int.Parse(hex.AsSpan(at, 2), NumberStyles.HexNumber) / 255.0;
            return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Channel(1) + 0.7152 * Channel(3) + 0.0722 * Channel(5);
    }
}

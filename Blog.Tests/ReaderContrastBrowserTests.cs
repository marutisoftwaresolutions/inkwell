using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;
using Xunit.Abstractions;

namespace Blog.Tests;

/// <summary>
/// Opt-in browser check: renders reader pages in headless Edge (or Chrome) and measures the contrast of every visible
/// piece of text against what is really behind it, in every preset and both colour schemes (WCAG AA: 4.5:1, or 3:1 for
/// large text). Source-scanning tests catch the wrong token in a view; this catches what only shows when the page is
/// composed: a link rule that wins over a button colour, a translucent box on a dark band, an inline colour saved by
/// the page builder.
///
/// Runs only when <c>INKWELL_BROWSER_TESTS=1</c>, a Chromium browser is installed (or named in <c>INKWELL_BROWSER</c>)
/// and the dev database is reachable; otherwise it returns without asserting, like the other render tests. It never
/// writes to the database: the app is hosted on a local port with the dev settings, and presets are switched in the
/// browser by changing <c>data-preset</c> on the body, which is the only thing the server emits per preset. Layouts are
/// whatever the dev site has selected; change them in Admin → Theme and re-run to cover another layout.
/// </summary>
public class ReaderContrastBrowserTests
{
    private readonly ITestOutputHelper _out;
    public ReaderContrastBrowserTests(ITestOutputHelper output) => _out = output;

    [Fact]
    public async Task Reader_pages_meet_contrast_in_every_preset_and_both_schemes()
    {
        if (Environment.GetEnvironmentVariable("INKWELL_BROWSER_TESTS") != "1")
        {
            _out.WriteLine("Skipped: set INKWELL_BROWSER_TESTS=1 to run the browser contrast check.");
            return;
        }
        var browser = FindBrowser();
        if (browser is null) { _out.WriteLine("Skipped: no Edge or Chrome found (set INKWELL_BROWSER)."); return; }

        var presets = PresetNames();
        using var factory = new WebApplicationFactory<Program>();
        var appPort = FreePort();
        factory.UseKestrel(appPort);
        factory.StartServer();
        var origin = $"http://localhost:{appPort}";
        using var http = new HttpClient { BaseAddress = new Uri(origin), Timeout = TimeSpan.FromSeconds(60) };

        HttpResponseMessage home;
        try { home = await http.GetAsync("/"); }
        catch (Exception e) { _out.WriteLine("Skipped: app did not answer (" + e.Message + ")."); return; }
        if (home.StatusCode != HttpStatusCode.OK) { _out.WriteLine($"Skipped: home page returned {(int)home.StatusCode} (dev database unreachable?)."); return; }

        var paths = await PagesToCheck(http);
        _out.WriteLine("Pages: " + string.Join(", ", paths));

        var cdpPort = FreePort();
        var profile = Path.Combine(Path.GetTempPath(), "inkwell-contrast-" + Guid.NewGuid().ToString("N"));
        using var proc = Process.Start(new ProcessStartInfo(browser,
            $"--headless=new --remote-debugging-port={cdpPort} --user-data-dir=\"{profile}\" --no-first-run --no-default-browser-check about:blank")
        { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true })!;
        var failures = new List<string>();
        var checkedPages = 0;
        try
        {
            using var cdp = await Cdp.OpenAsync(cdpPort);
            await cdp.SendAsync("Emulation.setDeviceMetricsOverride", new { width = 1280, height = 900, deviceScaleFactor = 1, mobile = false });
            foreach (var scheme in new[] { "light", "dark" })
            {
                await cdp.SendAsync("Emulation.setEmulatedMedia", new { features = new[] { new { name = "prefers-color-scheme", value = scheme } } });
                foreach (var path in paths)
                {
                    await cdp.SendAsync("Page.navigate", new { url = origin + path });
                    await cdp.WaitForLoadAsync();
                    foreach (var preset in presets)
                    {
                        var json = await cdp.EvaluateAsync(Probe.Replace("__PRESET__", preset));
                        checkedPages++;
                        foreach (var f in JsonSerializer.Deserialize<List<Finding>>(json) ?? new())
                            failures.Add(f.min == 0
                                ? $"{path}: \"{f.text}\" {f.where}"
                                : $"{path} {preset} {scheme}: \"{f.text}\" {f.ratio}:1 < {f.min}:1 ({f.where})");
                    }
                }
            }
        }
        finally
        {
            // On Windows the launched browser hands off to processes outside its tree, so Kill alone leaves them
            // running; Browser.close shuts every one down. Kill stays as the fallback.
            await Cdp.CloseBrowserAsync(cdpPort);
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); proc.WaitForExit(10_000); } catch { }
            // The browser releases its profile files a moment after it exits.
            for (var i = 0; i < 20 && Directory.Exists(profile); i++)
            {
                try { Directory.Delete(profile, recursive: true); } catch { await Task.Delay(500); }
            }
        }

        _out.WriteLine($"Checked {checkedPages} page renders ({paths.Count} pages x {presets.Count} presets x 2 schemes); {failures.Count} failures.");
        var unique = failures.Distinct().ToList();
        Assert.True(unique.Count == 0, "Contrast below WCAG AA:\n" + string.Join("\n", unique.Take(40)));
    }

    private sealed record Finding(string text, double ratio, double min, string where);

    /// <summary>Text elements whose colour, composited over what is really behind them, falls below AA.</summary>
    private const string Probe = """
        JSON.stringify((() => {
          // Colour transitions would be measured half-way between the previous preset and this one.
          if (!document.getElementById('contrast-check-still')) { const s = document.createElement('style'); s.id = 'contrast-check-still';
            s.textContent = '*,*::before,*::after{transition:none!important;animation:none!important}'; document.head.appendChild(s); }
          document.body.dataset.preset = '__PRESET__';
          void document.body.offsetHeight;
          // Any CSS colour (rgb, color(), oklab, oklch, color-mix results) to sRGB, through a 1x1 canvas: reading the
          // numbers out of the string took a translucent oklab header for black.
          const cv = window.__contrastCanvas || (window.__contrastCanvas = (() => { const c = document.createElement('canvas'); c.width = c.height = 1; return c.getContext('2d', { willReadFrequently: true }); })());
          const memo = window.__contrastMemo || (window.__contrastMemo = new Map());
          const parse = c => { if (!c || c === 'transparent') return { r: 0, g: 0, b: 0, a: 0 };
            if (memo.has(c)) return memo.get(c);
            cv.clearRect(0, 0, 1, 1); cv.fillStyle = '#000'; cv.fillStyle = c; cv.fillRect(0, 0, 1, 1);
            const d = cv.getImageData(0, 0, 1, 1).data;
            const a = d[3] / 255; const v = a > 0 ? { r: d[0], g: d[1], b: d[2], a } : { r: 0, g: 0, b: 0, a: 0 };
            memo.set(c, v); return v; };
          const blend = (f, b) => ({ r: f.r*f.a + b.r*(1-f.a), g: f.g*f.a + b.g*(1-f.a), b: f.b*f.a + b.b*(1-f.a), a: 1 });
          const lum = ({ r, g, b }) => { const f = v => { v /= 255; return v <= 0.03928 ? v / 12.92 : Math.pow((v + 0.055) / 1.055, 2.4); }; return 0.2126*f(r) + 0.7152*f(g) + 0.0722*f(b); };
          const bgOf = el => { const stack = []; for (let n = el; n; n = n.parentElement) { const s = getComputedStyle(n);
              const g = s.backgroundImage.includes('gradient') && s.backgroundImage.match(/(rgba?|hsla?|color|oklab|oklch|lab|lch)\([^)]*\)/);
              const c = g ? { ...parse(g[0]), a: 1 } : parse(s.backgroundColor);
              if (c.a > 0) { stack.push(c); if (c.a >= 1) break; } }
            let b = { r: 255, g: 255, b: 255, a: 1 }; for (let i = stack.length - 1; i >= 0; i--) b = blend(stack[i], b); return b; };
          const opacity = el => { let o = 1; for (let n = el; n; n = n.parentElement) o *= +getComputedStyle(n).opacity; return o; };
          // Text drawn over a picture (a hero image, a background photo) cannot be measured from colours: skip it.
          const overlaps = (a, b) => a.left < b.right && b.left < a.right && a.top < b.bottom && b.top < a.bottom;
          const overPicture = (el, r) => { const x = r.left + r.width / 2, y = r.top + r.height / 2;
            // Anywhere on the page: a picture in the same box, under the text, up to the first solid background.
            for (let n = el.parentElement; n; n = n.parentElement) {
              if (/url\(/.test(getComputedStyle(n).backgroundImage)) return true;
              for (const m of n.querySelectorAll(':scope > img, :scope > picture, :scope > video'))
                if (!m.contains(el) && overlaps(m.getBoundingClientRect(), r)) return true;
              if (parse(getComputedStyle(n).backgroundColor).a >= 1) break; }
            if (x < 0 || y < 0 || x > innerWidth || y > innerHeight) return false;
            for (const n of document.elementsFromPoint(x, y)) { if (n === el || el.contains(n)) continue;
              if (n.tagName === 'IMG' || n.tagName === 'VIDEO' || n.tagName === 'PICTURE' || /url\(/.test(getComputedStyle(n).backgroundImage)) return true;
              if (parse(getComputedStyle(n).backgroundColor).a >= 1) return false; }
            return false; };
          const out = [];
          for (const el of document.body.querySelectorAll('*')) {
            if (!Array.from(el.childNodes).some(n => n.nodeType === 3 && n.textContent.trim())) continue;
            if (el.closest('script, style, noscript, template, .sr-only, figure, picture, svg, [aria-hidden="true"]')) continue;
            const cs = getComputedStyle(el); const r = el.getBoundingClientRect();
            if (!r.width || !r.height || cs.visibility === 'hidden' || el.closest('[hidden]')) continue;
            const o = opacity(el); if (o < 0.15) continue;      // decorative watermarks and hidden-until-scrolled controls
            if (overPicture(el, r)) continue;
            const bg = bgOf(el); let fg = parse(cs.color); fg = blend({ ...fg, a: fg.a * o }, bg);
            const a = lum(fg), b = lum(bg); const ratio = +((Math.max(a, b) + 0.05) / (Math.min(a, b) + 0.05)).toFixed(2);
            const size = parseFloat(cs.fontSize), bold = +cs.fontWeight >= 700;
            const min = (size >= 24 || (bold && size >= 18.66)) ? 3 : 4.5;
            if (ratio < min) out.push({ text: el.textContent.trim().slice(0, 40), ratio, min,
              where: el.tagName.toLowerCase() + (el.closest('[id]') ? ' in #' + el.closest('[id]').id : '') });
          }
          // A layout's own heading colour that lost to the site-wide heading rule (.inkwell-root h2): Bento's white
          // titles on photos rendered in the page text colour. Text over a picture is skipped above, so this is the
          // only way to see it. Flagged only when the heading ends up in exactly the plain heading colour.
          const plain = document.createElement('h2'); plain.style.cssText = 'position:absolute;visibility:hidden';
          document.body.appendChild(plain); const plainColour = getComputedStyle(plain).color; plain.remove();
          const resolve = c => { const p = document.createElement('span'); p.style.color = c; document.body.appendChild(p); const v = getComputedStyle(p).color; p.remove(); return v; };
          for (const st of document.querySelectorAll('body style')) {
            let rules; try { rules = st.sheet.cssRules; } catch { continue; }
            for (const ru of rules) {
              if (!ru.selectorText || !ru.style || !ru.style.color) continue;
              let els; try { els = document.querySelectorAll(ru.selectorText); } catch { continue; }
              const want = resolve(ru.style.color);
              for (const h of els) {
                if (!/^H[1-3]$/.test(h.tagName)) continue;
                const got = getComputedStyle(h).color;
                if (got !== want && got === plainColour && want !== plainColour)
                  out.push({ text: h.textContent.trim().slice(0, 40), ratio: 0, min: 0,
                    where: 'layout colour ' + want + ' from "' + ru.selectorText + '" overridden by the site-wide heading rule' });
              }
            }
          }
          return out;
        })())
        """;

    private static async Task<List<string>> PagesToCheck(HttpClient http)
    {
        var paths = new List<string> { "/" };
        try
        {
            var sitemap = await http.GetStringAsync("/sitemap.xml");
            var blocks = Regex.Matches(sitemap, "<url>(.*?)</url>", RegexOptions.Singleline).Select(m => m.Groups[1].Value).ToList();
            string? First(Func<string, bool> pick)
            {
                var block = blocks.FirstOrDefault(pick);
                var loc = block is null ? null : Regex.Match(block, "<loc>([^<]+)</loc>").Groups[1].Value;
                return string.IsNullOrEmpty(loc) ? null : new Uri(loc).PathAndQuery;
            }
            foreach (var p in new[]
            {
                First(b => b.Contains("<priority>0.8</priority>")),   // a post
                First(b => b.Contains("<priority>0.6</priority>")),   // a CMS page
                First(b => b.Contains("/category/")),
                First(b => b.Contains("/author/")),
            })
                if (p is not null && !paths.Contains(p)) paths.Add(p);
        }
        catch { /* sitemap unavailable: home page only, plus the fixed routes below */ }
        paths.Add("/series");
        paths.Add("/this-page-does-not-exist-contrast-check");
        return paths;
    }

    private static List<string> PresetNames()
    {
        var css = File.ReadAllText(Path.Combine(ListingHeadingSourceTests.RepoRoot(), "Blog.Web", "wwwroot", "css", "inkwell.css"));
        var names = Regex.Matches(css, @"data-preset=""([a-z]+)""").Select(m => m.Groups[1].Value).ToHashSet();
        names.Add("cream");   // the default preset has no selector of its own
        return names.OrderBy(n => n).ToList();
    }

    private static string? FindBrowser()
    {
        var named = Environment.GetEnvironmentVariable("INKWELL_BROWSER");
        if (!string.IsNullOrEmpty(named)) return File.Exists(named) ? named : null;
        var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var candidates = new[]
        {
            Path.Combine(pf86, "Microsoft", "Edge", "Application", "msedge.exe"),
            Path.Combine(pf, "Microsoft", "Edge", "Application", "msedge.exe"),
            Path.Combine(pf, "Google", "Chrome", "Application", "chrome.exe"),
            "/usr/bin/microsoft-edge", "/usr/bin/google-chrome", "/usr/bin/chromium", "/usr/bin/chromium-browser",
        };
        return candidates.FirstOrDefault(File.Exists);
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    /// <summary>The few Chrome DevTools Protocol calls the check needs, over the BCL WebSocket client.</summary>
    private sealed class Cdp : IDisposable
    {
        private readonly ClientWebSocket _ws = new();
        private int _id;

        public static async Task<Cdp> OpenAsync(int port)
        {
            using var http = new HttpClient();
            string? wsUrl = null;
            for (var i = 0; i < 60 && wsUrl is null; i++)
            {
                try
                {
                    using var res = await http.PutAsync($"http://127.0.0.1:{port}/json/new?about:blank", null);
                    using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
                    wsUrl = doc.RootElement.GetProperty("webSocketDebuggerUrl").GetString();
                }
                catch { await Task.Delay(500); }
            }
            if (wsUrl is null) throw new InvalidOperationException("The browser's debugging port did not open.");
            var cdp = new Cdp();
            await cdp._ws.ConnectAsync(new Uri(wsUrl), CancellationToken.None);
            return cdp;
        }

        /// <summary>Asks the whole browser to quit and waits until its debugging port stops answering.</summary>
        public static async Task CloseBrowserAsync(int port)
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            try
            {
                using var doc = JsonDocument.Parse(await http.GetStringAsync($"http://127.0.0.1:{port}/json/version"));
                using var ws = new ClientWebSocket();
                await ws.ConnectAsync(new Uri(doc.RootElement.GetProperty("webSocketDebuggerUrl").GetString()!), CancellationToken.None);
                var bytes = JsonSerializer.SerializeToUtf8Bytes(new { id = 1, method = "Browser.close" });
                await ws.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None);
            }
            catch { return; }   // already gone
            for (var i = 0; i < 40; i++)
            {
                try { await http.GetStringAsync($"http://127.0.0.1:{port}/json/version"); await Task.Delay(250); }
                catch { await Task.Delay(500); return; }
            }
        }

        public async Task<JsonElement> SendAsync(string method, object? parameters = null)
        {
            var id = ++_id;
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new { id, method, @params = parameters ?? new { } });
            await _ws.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            while (true)
            {
                using var doc = JsonDocument.Parse(await ReceiveAsync(timeout.Token));
                if (!doc.RootElement.TryGetProperty("id", out var got) || got.GetInt32() != id) continue;   // events and stale replies
                if (doc.RootElement.TryGetProperty("error", out var err)) throw new InvalidOperationException(method + ": " + err);
                return doc.RootElement.GetProperty("result").Clone();
            }
        }

        public async Task WaitForLoadAsync()
        {
            for (var i = 0; i < 120; i++)
            {
                if (await EvaluateAsync("document.readyState") == "complete") { await Task.Delay(250); return; }
                await Task.Delay(250);
            }
            throw new TimeoutException("Page did not finish loading.");
        }

        public async Task<string> EvaluateAsync(string expression)
        {
            var r = await SendAsync("Runtime.evaluate", new { expression, returnByValue = true });
            if (r.TryGetProperty("exceptionDetails", out var ex)) throw new InvalidOperationException("Probe failed: " + ex);
            return r.GetProperty("result").GetProperty("value").GetString() ?? "";
        }

        private async Task<string> ReceiveAsync(CancellationToken ct)
        {
            var buffer = new byte[64 * 1024];
            using var ms = new MemoryStream();
            WebSocketReceiveResult res;
            do
            {
                res = await _ws.ReceiveAsync(buffer, ct);
                if (res.MessageType == WebSocketMessageType.Close) throw new InvalidOperationException("Browser closed the connection.");
                ms.Write(buffer, 0, res.Count);
            } while (!res.EndOfMessage);
            return Encoding.UTF8.GetString(ms.ToArray());
        }

        public void Dispose() { try { _ws.Abort(); } catch { } _ws.Dispose(); }
    }
}

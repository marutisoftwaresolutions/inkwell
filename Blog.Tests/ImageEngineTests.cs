using System.Text.RegularExpressions;
using Blog.Web.Services;
using Blog.Web.Services.Imaging;
using Microsoft.Extensions.Logging.Abstractions;
using SkiaSharp;
using Xunit;

namespace Blog.Tests;

/// <summary>
/// The picture engine (SkiaSharp behind <see cref="ImageEngine"/>): which formats it opens, how it refuses damaged
/// or oversized pictures, that camera pictures come out upright, that animations are kept, and that the social card
/// draws with the bundled fonts. Also the guards that keep the library behind one file and the build honest about
/// advisories.
/// </summary>
public class ImageEngineTests
{
    private static string Web => Path.Combine(ListingHeadingSourceTests.RepoRoot(), "Blog.Web");

    private static IEnumerable<string> WebSources() =>
        Directory.EnumerateFiles(Web, "*.*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".cs") || f.EndsWith(".cshtml"))
            .Where(f => !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar)
                     && !f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar));

    // ── One file knows the library ──────────────────────────────────────────────────────────────

    [Fact]
    public void Only_the_engine_names_the_image_library()
    {
        foreach (var file in WebSources())
        {
            if (Path.GetFileName(file) == "ImageEngine.cs") continue;
            var source = File.ReadAllText(file);
            Assert.False(source.Contains("SkiaSharp"), Path.GetFileName(file) + " uses SkiaSharp directly; go through ImageEngine");
            Assert.False(source.Contains("SixLabors"), Path.GetFileName(file) + " still uses ImageSharp");
        }
        var project = File.ReadAllText(Path.Combine(Web, "Blog.Web.csproj"));
        Assert.DoesNotContain("SixLabors", project);
        Assert.Contains("Include=\"SkiaSharp\"", project);
        Assert.Contains("SkiaSharp.NativeAssets.Linux.NoDependencies", project);
    }

    [Fact]
    public void The_on_request_resizer_is_gone_and_the_notices_ship()
    {
        var program = File.ReadAllText(Path.Combine(Web, "Program.cs"));
        Assert.DoesNotContain("ImageSharp", program);
        foreach (var asset in new[] { "SkiaSharp-THIRD-PARTY-NOTICES.txt", "SkiaSharp-LICENSE.txt", "Fonts/Geist-Regular.ttf", "Fonts/Geist-Bold.ttf", "Fonts/Geist-OFL.txt" })
            Assert.True(File.Exists(Path.Combine(Web, "Assets", asset)), asset + " is missing from Blog.Web/Assets");
        var notices = File.ReadAllText(Path.Combine(Web, "Assets", "SkiaSharp-THIRD-PARTY-NOTICES.txt"));
        Assert.Contains("freetype", notices, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("libjpeg-turbo", notices, StringComparison.OrdinalIgnoreCase);

        var readme = File.ReadAllText(Path.Combine(ListingHeadingSourceTests.RepoRoot(), "README.md"));
        Assert.Contains("The FreeType Project", readme);
        Assert.Contains("Independent JPEG Group", readme);
    }

    // ── Formats ─────────────────────────────────────────────────────────────────────────────────

    // A little-endian TIFF header and a BigTIFF header: formats Inkwell never opens.
    private static readonly byte[] Tiff = { 0x49, 0x49, 0x2A, 0x00, 0x08, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 };
    private static readonly byte[] BigTiff = { 0x49, 0x49, 0x2B, 0x00, 0x08, 0x00, 0x00, 0x00, 0x10, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 };

    [Fact]
    public void The_format_is_decided_by_signature_and_only_five_are_opened()
    {
        Assert.Equal(PictureFormat.Png, ImageEngine.Sniff(TestPictures.Png(3, 2)));
        Assert.Equal(PictureFormat.Jpeg, ImageEngine.Sniff(TestPictures.Jpeg(3, 2)));
        Assert.Equal(PictureFormat.Webp, ImageEngine.Sniff(TestPictures.Webp(3, 2)));
        Assert.Equal(PictureFormat.Gif, ImageEngine.Sniff(TestPictures.AnimatedGif()));

        foreach (var other in new[] { Tiff, BigTiff, "<svg xmlns=\"http://www.w3.org/2000/svg\"/>"u8.ToArray(), new byte[] { 0, 0, 1, 0, 1, 0 } /* ICO */, Array.Empty<byte>() })
        {
            Assert.Null(ImageEngine.Sniff(other));
            Assert.Null(ImageEngine.Identify(other));
            Assert.Throws<PictureDecodeException>(() => ImageEngine.Decode(other));
            Assert.False(ImageGuard.IsPicture(other));
        }
        ImageGuard.Check(Tiff);   // not a picture the engine opens: passes the size check undecoded, refused by the signature check
    }

    [Fact]
    public void Header_and_decode_report_the_true_size()
    {
        var png = TestPictures.Png(30, 20);
        Assert.Equal(new PictureHeader(30, 20, 1, PictureFormat.Png), ImageEngine.Identify(png));
        using var picture = ImageEngine.Decode(png);
        Assert.Equal((30, 20), (picture.Width, picture.Height));

        ImageEngine.ResizeToFit(picture, 15, 0);
        Assert.Equal((15, 10), (picture.Width, picture.Height));
        ImageEngine.ResizeToFit(picture, 500, 500);                // never enlarges
        Assert.Equal((15, 10), (picture.Width, picture.Height));

        ImageEngine.Crop(picture, 5, 2, 6, 4);
        var cropped = ImageEngine.Encode(picture, PictureFormat.Png);
        Assert.Equal((6, 4), TestPictures.Size(cropped));
        Assert.Throws<NotSupportedException>(() => ImageEngine.Encode(picture, PictureFormat.Gif));
        Assert.False(ImageEngine.CanWrite(PictureFormat.Gif));
        Assert.Equal(PictureFormat.Jpeg, ImageEngine.FormatOfExtension(".JPEG"));
        Assert.Null(ImageEngine.FormatOfExtension(".tif"));
    }

    // ── Refusals ────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void A_picture_over_the_pixel_limit_is_refused_from_its_header()
    {
        // A tiny PNG whose header declares 8000 x 6000 (48 megapixels): refused before any pixel is decoded.
        var bomb = PngWithHeader(8000, 6000);
        Assert.Equal((8000, 6000), (ImageEngine.Identify(bomb)!.Width, ImageEngine.Identify(bomb)!.Height));
        Assert.Throws<ImageTooLargeException>(() => ImageGuard.Check(bomb));
        Assert.Throws<ImageTooLargeException>(() => ImageEngine.Decode(bomb));
    }

    [Fact]
    public void A_truncated_picture_is_refused_not_half_decoded()
    {
        using var bitmap = new SKBitmap(new SKImageInfo(64, 64, SKColorType.Rgba8888, SKAlphaType.Premul));
        var random = new Random(7);
        for (var y = 0; y < 64; y++) for (var x = 0; x < 64; x++) bitmap.SetPixel(x, y, new SKColor((byte)random.Next(256), (byte)random.Next(256), (byte)random.Next(256)));
        var png = TestPictures.Encode(bitmap, SKEncodedImageFormat.Png);
        var truncated = png.Take(png.Length / 2).ToArray();
        Assert.Throws<PictureDecodeException>(() => ImageEngine.Decode(truncated));
    }

    // ── Orientation ─────────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(1, 40, 20, "left-red")]
    [InlineData(3, 40, 20, "left-blue")]
    [InlineData(6, 20, 40, "top-red")]
    [InlineData(8, 20, 40, "top-blue")]
    public void A_camera_picture_is_turned_upright(ushort orientation, int width, int height, string expected)
    {
        var jpeg = TestPictures.JpegWithOrientation(40, 20, orientation);
        var header = ImageEngine.Identify(jpeg)!;
        Assert.Equal((width, height), (header.Width, header.Height));

        using var picture = ImageEngine.Decode(jpeg);
        Assert.Equal((width, height), (picture.Width, picture.Height));
        using var upright = TestPictures.Decode(ImageEngine.Encode(picture, PictureFormat.Png));
        var (first, last) = expected.StartsWith("top")
            ? (upright.GetPixel(width / 2, 3), upright.GetPixel(width / 2, height - 4))
            : (upright.GetPixel(3, height / 2), upright.GetPixel(width - 4, height / 2));
        var redFirst = expected.EndsWith("red");
        Assert.True(IsRed(redFirst ? first : last), $"expected red at the {(redFirst ? "start" : "end")}, got {(redFirst ? first : last)}");
        Assert.True(IsBlue(redFirst ? last : first), $"expected blue at the {(redFirst ? "end" : "start")}, got {(redFirst ? last : first)}");
    }

    private static bool IsRed(SKColor c) => c.Red > 180 && c.Blue < 80;
    private static bool IsBlue(SKColor c) => c.Blue > 180 && c.Red < 80;

    // ── Uploads ─────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task An_animated_gif_is_kept_and_a_still_picture_becomes_webp()
    {
        var root = Path.Combine(Path.GetTempPath(), "inkwell-engine-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var service = new ImageProcessingService(new ResponsiveImagesTests.Env(root), NullLogger<ImageProcessingService>.Instance);

            var gif = TestPictures.AnimatedGif(3);
            Assert.Equal(3, ImageEngine.Identify(gif)!.Frames);
            var kept = await service.SaveImageAsync(new MemoryStream(gif), "spinner.gif", "image/gif", "images", convertToWebp: true);
            Assert.False(kept.ConvertedToWebp);
            Assert.EndsWith(".gif", kept.FileName);
            Assert.Equal((1, 1), (kept.Width, kept.Height));
            Assert.Equal(gif, await File.ReadAllBytesAsync(Path.Combine(root, "uploads", "images", kept.FileName)));

            var still = await service.SaveImageAsync(new MemoryStream(TestPictures.Jpeg(50, 40)), "photo.jpg", "image/jpeg", "images", convertToWebp: true);
            Assert.True(still.ConvertedToWebp);
            Assert.EndsWith(".webp", still.FileName);
            Assert.Equal((50, 40), (still.Width, still.Height));
            Assert.Equal(PictureFormat.Webp, ImageEngine.Sniff(await File.ReadAllBytesAsync(Path.Combine(root, "uploads", "images", still.FileName))));

            await Assert.ThrowsAsync<NotAPictureException>(() =>
                service.SaveImageAsync(new MemoryStream(Tiff), "scan.png", "image/png", "images", convertToWebp: true));
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { /* temp */ }
        }
    }

    [Fact]
    public void An_upload_is_checked_by_signature_before_anything_decodes_it()
    {
        var source = File.ReadAllText(Path.Combine(Web, "Services", "ImageProcessingService.cs"));
        var signature = source.IndexOf("!ImageGuard.IsPicture(bytes)", StringComparison.Ordinal);
        var decode = source.IndexOf("ImageGuard.Check(bytes)", StringComparison.Ordinal);
        Assert.True(signature > 0 && decode > 0);
        Assert.True(signature < decode, "the signature check must come before the size check, which reads the header with the image library");

        // The profile photo had no size check before the engine; decoding now refuses an oversized picture itself.
        var account = File.ReadAllText(Path.Combine(Web, "Controllers", "AccountController.cs"));
        Assert.Contains("ImageEngine.DecodeAsync(input)", account);
        Assert.Contains("catch (Blog.Web.Services.ImageTooLargeException)", account);
    }

    // ── Social card ─────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void The_social_card_is_drawn_with_the_bundled_fonts()
    {
        Assert.True(ImageEngine.CardFontsPresent, "Geist fonts are not copied to the output folder: " + ImageEngine.FontFolder);
        var png = ImageEngine.RenderSocialCard("A fairly long title that has to wrap onto a second line on the card", "Example Site", "Guides", "by Sam");
        using var card = TestPictures.Decode(png);
        Assert.Equal((1200, 630), (card.Width, card.Height));
        Assert.Equal(new SKColor(0x63, 0x66, 0xf1), card.GetPixel(4, 300));       // accent bar

        // Some text was drawn: white pixels in the title area.
        var white = 0;
        for (var y = 190; y < 330; y += 2) for (var x = 56; x < 1100; x += 2) if (card.GetPixel(x, y).Red > 240) white++;
        Assert.True(white > 200, "no title text on the card");
    }

    // ── Advisories ──────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void The_build_fails_on_any_advisory_that_is_not_accepted_with_a_reason()
    {
        var root = ListingHeadingSourceTests.RepoRoot();
        var workflow = File.ReadAllText(Path.Combine(root, ".github", "workflows", "build-and-test.yml"));
        Assert.Contains("package --vulnerable --include-transitive", workflow);
        Assert.Contains(".github/accepted-advisories.txt", workflow);
        Assert.Contains("comm -23 found.txt accepted.txt > unaccepted.txt", workflow);
        Assert.Contains("if [ -s unaccepted.txt ]; then", workflow);

        var lines = File.ReadAllLines(Path.Combine(root, ".github", "accepted-advisories.txt"))
            .Where(l => l.Trim().Length > 0 && !l.StartsWith('#')).ToList();
        var ids = new HashSet<string>();
        foreach (var line in lines)
        {
            var m = Regex.Match(line, @"^(GHSA-[0-9a-z]{4}-[0-9a-z]{4}-[0-9a-z]{4})\s+(.+)$");
            Assert.True(m.Success, "not an advisory id followed by a reason: " + line);
            Assert.True(m.Groups[2].Value.Trim().Length >= 30, "the reason is too short to be one: " + line);
            Assert.True(ids.Add(m.Groups[1].Value), "listed twice: " + m.Groups[1].Value);
            Assert.True(line.Contains("Not reachable") != line.Contains("OPEN"), "say either \"Not reachable\" or \"OPEN\", not both and not neither: " + line);
        }
        // The ImageSharp advisories went with the library.
        Assert.DoesNotContain(lines, l => l.Contains("ImageSharp") || l.Contains("TIFF"));
    }

    // ── Helpers ─────────────────────────────────────────────────────────────────────────────────

    private static byte[] PngWithHeader(int width, int height)
    {
        var png = new List<byte> { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        var ihdr = new List<byte>();
        ihdr.AddRange(BigEndian(width)); ihdr.AddRange(BigEndian(height));
        ihdr.AddRange(new byte[] { 8, 2, 0, 0, 0 });                        // 8-bit RGB
        Chunk(png, "IHDR", ihdr.ToArray());
        Chunk(png, "IDAT", new byte[] { 0x78, 0x9C, 0x03, 0x00, 0x00, 0x00, 0x00, 0x01 });
        Chunk(png, "IEND", Array.Empty<byte>());
        return png.ToArray();
    }

    private static void Chunk(List<byte> png, string type, byte[] data)
    {
        png.AddRange(BigEndian(data.Length));
        var typed = System.Text.Encoding.ASCII.GetBytes(type).Concat(data).ToArray();
        png.AddRange(typed);
        png.AddRange(BigEndian((int)Crc32(typed)));
    }

    private static byte[] BigEndian(int value) => new[] { (byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value };

    private static uint Crc32(byte[] bytes)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in bytes)
        {
            crc ^= b;
            for (var k = 0; k < 8; k++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }
        return ~crc;
    }
}

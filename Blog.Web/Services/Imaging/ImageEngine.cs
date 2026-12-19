using SkiaSharp;

namespace Blog.Web.Services.Imaging;

/// <summary>The picture formats Inkwell reads. Anything else is not opened at all.</summary>
public enum PictureFormat { Jpeg, Png, Gif, Webp, Bmp }

/// <summary>What the header of a picture says, with width and height as the picture is meant to be seen (EXIF orientation applied).</summary>
public sealed record PictureHeader(int Width, int Height, int Frames, PictureFormat Format);

/// <summary>Bytes that claim a picture format but cannot be decoded as one (corrupt, truncated, or not the format at all).</summary>
public sealed class PictureDecodeException : Exception
{
    public PictureDecodeException(string message) : base(message) { }
}

/// <summary>A decoded picture, upright, in memory. Dispose it.</summary>
public sealed class Picture : IDisposable
{
    internal SKBitmap Bitmap { get; private set; }
    internal Picture(SKBitmap bitmap) => Bitmap = bitmap;
    public int Width => Bitmap.Width;
    public int Height => Bitmap.Height;
    internal void Replace(SKBitmap next) { var old = Bitmap; Bitmap = next; old.Dispose(); }
    public void Dispose() => Bitmap.Dispose();
}

/// <summary>
/// Every picture operation Inkwell performs, and the only file that knows which library performs them (SkiaSharp,
/// MIT, with native components under the licences in <c>Assets/SkiaSharp-THIRD-PARTY-NOTICES.txt</c>). Replacing
/// the library again means rewriting this file; <c>ImageEngineTests</c> fails if any other file names it.
/// <list type="bullet">
/// <item><b>Formats.</b> Only JPEG, PNG, GIF, WebP and BMP are opened, and the format is decided by the file's
/// signature before the library sees a byte, so its other decoders (camera RAW/DNG, ICO, WBMP, and anything added
/// later) are unreachable whatever a file is called. Output is JPEG, PNG or WebP; there is no GIF writer.</item>
/// <item><b>Size.</b> <see cref="Decode(byte[])"/> refuses a picture over <see cref="ImageGuard.MaxPixels"/> from
/// its header, before decoding.</item>
/// <item><b>Orientation.</b> A camera picture stored sideways with an EXIF orientation is turned upright on decode,
/// so the stored copy (which carries no EXIF) is upright too. Width and height are reported upright.</item>
/// <item><b>Damage.</b> A truncated or corrupt file is refused, not decoded into a partly grey picture.</item>
/// <item><b>Animation.</b> Only the first frame is decoded. Callers keep animated files as they are.</item>
/// </list>
/// </summary>
public static class ImageEngine
{
    // ── Identify ──────────────────────────────────────────────────────────────────────────────────

    /// <summary>The format named by the file's first bytes, or null for anything Inkwell does not open.</summary>
    public static PictureFormat? Sniff(ReadOnlySpan<byte> b)
    {
        if (b.Length >= 8 && b.StartsWith(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A })) return PictureFormat.Png;
        if (b.Length >= 3 && b.StartsWith(new byte[] { 0xFF, 0xD8, 0xFF })) return PictureFormat.Jpeg;
        if (b.Length >= 6 && (b.StartsWith("GIF87a"u8) || b.StartsWith("GIF89a"u8))) return PictureFormat.Gif;
        if (b.Length >= 12 && b.StartsWith("RIFF"u8) && b.Slice(8, 4).SequenceEqual("WEBP"u8)) return PictureFormat.Webp;
        if (b.Length >= 26 && b.StartsWith("BM"u8)) return PictureFormat.Bmp;
        return null;
    }

    /// <summary>The header of a picture, or null when the bytes are not a picture Inkwell opens or the header is unreadable.</summary>
    public static PictureHeader? Identify(byte[] bytes)
    {
        if (Sniff(bytes) is not { } format) return null;
        using var data = SKData.CreateCopy(bytes);
        using var codec = SKCodec.Create(data);
        return codec is null ? null : HeaderOf(codec, format);
    }

    public static PictureHeader? Identify(string path)
    {
        Span<byte> head = stackalloc byte[32];
        int read;
        using (var fs = File.OpenRead(path)) read = fs.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
        if (Sniff(head[..read]) is not { } format) return null;
        using var stream = new SKFileStream(path);
        if (!stream.IsValid) return null;
        using var codec = SKCodec.Create(stream);
        return codec is null ? null : HeaderOf(codec, format);
    }

    /// <summary>
    /// The size a PNG, GIF or BMP header declares, read from fixed offsets without the library. Used by
    /// <see cref="ImageGuard"/> when the library refuses a header outright (a 30000 x 30000 PNG with no pixel data),
    /// so such a file is still reported as too large rather than passed on as unreadable. Null for JPEG and WebP,
    /// whose size is not at a fixed offset; the library's refusal stands for those.
    /// </summary>
    public static (int Width, int Height)? DeclaredSize(ReadOnlySpan<byte> b)
    {
        switch (Sniff(b))
        {
            case PictureFormat.Png when b.Length >= 24 && b.Slice(12, 4).SequenceEqual("IHDR"u8):
                return (System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(b[16..]), System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(b[20..]));
            case PictureFormat.Gif when b.Length >= 10:
                return (System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(b[6..]), System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(b[8..]));
            case PictureFormat.Bmp:
                var height = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(b[22..]);
                return (System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(b[18..]), height == int.MinValue ? int.MaxValue : Math.Abs(height));
            default:
                return null;
        }
    }

    private static PictureHeader HeaderOf(SKCodec codec, PictureFormat format)
    {
        var (w, h) = SwapsAxes(codec.EncodedOrigin) ? (codec.Info.Height, codec.Info.Width) : (codec.Info.Width, codec.Info.Height);
        return new PictureHeader(w, h, Math.Max(1, codec.FrameCount), format);
    }

    private static bool SwapsAxes(SKEncodedOrigin o) =>
        o is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;

    // ── Decode ────────────────────────────────────────────────────────────────────────────────────

    /// <summary>Decodes the first frame, upright. Throws <see cref="PictureDecodeException"/> or <see cref="ImageTooLargeException"/>.</summary>
    public static Picture Decode(byte[] bytes)
    {
        if (Sniff(bytes) is null) throw new PictureDecodeException("Not a JPEG, PNG, GIF, WebP or BMP picture.");
        using var data = SKData.CreateCopy(bytes);
        using var codec = SKCodec.Create(data) ?? throw new PictureDecodeException("The picture's header cannot be read.");
        return DecodeFrom(codec);
    }

    public static Picture Decode(string path) => Decode(File.ReadAllBytes(path));

    public static async Task<Picture> DecodeAsync(Stream input, CancellationToken ct = default)
    {
        using var ms = new MemoryStream();
        await input.CopyToAsync(ms, ct);
        return Decode(ms.ToArray());
    }

    private static Picture DecodeFrom(SKCodec codec)
    {
        var info = codec.Info;
        if (!ImageGuard.Allows(info.Width, info.Height, Math.Max(1, codec.FrameCount)))
            throw new ImageTooLargeException(ImageGuard.Message);

        var target = new SKImageInfo(info.Width, info.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
        var bitmap = new SKBitmap(target);
        var result = codec.GetPixels(target, bitmap.GetPixels());
        if (result != SKCodecResult.Success)
        {
            bitmap.Dispose();
            throw new PictureDecodeException($"The picture could not be decoded ({result}).");
        }
        var picture = new Picture(bitmap);
        if (codec.EncodedOrigin != SKEncodedOrigin.TopLeft) picture.Replace(Orient(bitmap, codec.EncodedOrigin));
        return picture;
    }

    // Draws the stored pixels onto an upright canvas. The matrices follow EXIF orientations 2 to 8.
    private static SKBitmap Orient(SKBitmap src, SKEncodedOrigin origin)
    {
        var swap = SwapsAxes(origin);
        var dst = new SKBitmap(new SKImageInfo(swap ? src.Height : src.Width, swap ? src.Width : src.Height, src.ColorType, src.AlphaType));
        using var canvas = new SKCanvas(dst);
        float w = src.Width, h = src.Height;
        switch (origin)
        {
            case SKEncodedOrigin.TopRight: canvas.Scale(-1, 1); canvas.Translate(-w, 0); break;                                   // 2: mirror
            case SKEncodedOrigin.BottomRight: canvas.RotateDegrees(180); canvas.Translate(-w, -h); break;                         // 3: 180
            case SKEncodedOrigin.BottomLeft: canvas.Scale(1, -1); canvas.Translate(0, -h); break;                                 // 4: flip
            case SKEncodedOrigin.LeftTop: canvas.RotateDegrees(90); canvas.Scale(1, -1); break;                                    // 5: transpose
            case SKEncodedOrigin.RightTop: canvas.Translate(h, 0); canvas.RotateDegrees(90); break;                                // 6: 90 clockwise
            case SKEncodedOrigin.RightBottom: canvas.Translate(h, w); canvas.RotateDegrees(90); canvas.Scale(-1, 1); break;         // 7: transverse
            case SKEncodedOrigin.LeftBottom: canvas.Translate(0, w); canvas.RotateDegrees(-90); break;                             // 8: 90 anticlockwise
        }
        canvas.DrawBitmap(src, 0, 0);
        return dst;
    }

    // ── Change ────────────────────────────────────────────────────────────────────────────────────

    /// <summary>Scales to fit inside <paramref name="maxWidth"/> × <paramref name="maxHeight"/> (0 = no limit on that side), keeping the shape. Never enlarges.</summary>
    public static void ResizeToFit(Picture picture, int maxWidth, int maxHeight)
    {
        double scale = 1;
        if (maxWidth > 0) scale = Math.Min(scale, (double)maxWidth / picture.Width);
        if (maxHeight > 0) scale = Math.Min(scale, (double)maxHeight / picture.Height);
        if (scale >= 1) return;
        var w = Math.Max(1, (int)Math.Round(picture.Width * scale));
        var h = Math.Max(1, (int)Math.Round(picture.Height * scale));
        var resized = picture.Bitmap.Resize(new SKImageInfo(w, h, picture.Bitmap.ColorType, picture.Bitmap.AlphaType),
            new SKSamplingOptions(SKCubicResampler.Mitchell)) ?? throw new PictureDecodeException("The picture could not be resized.");
        picture.Replace(resized);
    }

    /// <summary>A copy scaled to fit, leaving the original untouched.</summary>
    public static Picture CloneResized(Picture picture, int maxWidth, int maxHeight)
    {
        var copy = new Picture(picture.Bitmap.Copy() ?? throw new PictureDecodeException("The picture could not be copied."));
        ResizeToFit(copy, maxWidth, maxHeight);
        return copy;
    }

    /// <summary>Keeps only the given rectangle, which the caller has already clamped inside the picture.</summary>
    public static void Crop(Picture picture, int x, int y, int width, int height)
    {
        var area = new SKRectI(x, y, x + width, y + height);
        var cropped = new SKBitmap(new SKImageInfo(width, height, picture.Bitmap.ColorType, picture.Bitmap.AlphaType));
        if (!picture.Bitmap.ExtractSubset(cropped, area)) { cropped.Dispose(); throw new PictureDecodeException("The area is outside the picture."); }
        // ExtractSubset shares pixels with the source; copy so the source can be released.
        var owned = cropped.Copy();
        cropped.Dispose();
        picture.Replace(owned ?? throw new PictureDecodeException("The picture could not be cropped."));
    }

    // ── Encode ────────────────────────────────────────────────────────────────────────────────────

    /// <summary>Whether <see cref="Encode"/> can write this format (GIF and BMP cannot).</summary>
    public static bool CanWrite(PictureFormat format) => format is PictureFormat.Jpeg or PictureFormat.Png or PictureFormat.Webp;

    /// <summary>The bytes of the picture in <paramref name="format"/>. Quality applies to JPEG and WebP.</summary>
    public static byte[] Encode(Picture picture, PictureFormat format, int quality = 80)
    {
        var skFormat = format switch
        {
            PictureFormat.Jpeg => SKEncodedImageFormat.Jpeg,
            PictureFormat.Png => SKEncodedImageFormat.Png,
            PictureFormat.Webp => SKEncodedImageFormat.Webp,
            _ => throw new NotSupportedException($"Inkwell does not write {format} pictures."),
        };
        using var image = SKImage.FromBitmap(picture.Bitmap);
        using var data = image.Encode(skFormat, quality) ?? throw new PictureDecodeException($"The picture could not be written as {format}.");
        return data.ToArray();
    }

    public static Task SaveAsync(Picture picture, string path, PictureFormat format, int quality = 80, CancellationToken ct = default) =>
        File.WriteAllBytesAsync(path, Encode(picture, format, quality), ct);

    /// <summary>The format for a file extension (".jpg", "png" ...), or null.</summary>
    public static PictureFormat? FormatOfExtension(string extension) => extension.TrimStart('.').ToLowerInvariant() switch
    {
        "jpg" or "jpeg" => PictureFormat.Jpeg,
        "png" => PictureFormat.Png,
        "gif" => PictureFormat.Gif,
        "webp" => PictureFormat.Webp,
        "bmp" => PictureFormat.Bmp,
        _ => null,
    };

    // ── Social card ───────────────────────────────────────────────────────────────────────────────

    /// <summary>The fonts the card is drawn with, shipped in Assets/Fonts (Geist, SIL Open Font License).</summary>
    public static string FontFolder => Path.Combine(AppContext.BaseDirectory, "Assets", "Fonts");

    private static readonly Lazy<(SKTypeface Regular, SKTypeface Bold)> Fonts = new(() =>
    {
        SKTypeface Load(string file, SKFontStyleWeight fallbackWeight) =>
            SKTypeface.FromFile(Path.Combine(FontFolder, file))
            ?? SKTypeface.FromFamilyName(null, fallbackWeight, SKFontStyleWidth.Normal, SKFontStyleSlant.Upright)
            ?? SKTypeface.Default;
        return (Load("Geist-Regular.ttf", SKFontStyleWeight.Normal), Load("Geist-Bold.ttf", SKFontStyleWeight.Bold));
    });

    /// <summary>True when the bundled card fonts were found (false means a system font is standing in).</summary>
    public static bool CardFontsPresent =>
        File.Exists(Path.Combine(FontFolder, "Geist-Regular.ttf")) && File.Exists(Path.Combine(FontFolder, "Geist-Bold.ttf"));

    /// <summary>The 1200 × 630 PNG social card: site name, category, wrapped title, author.</summary>
    public static byte[] RenderSocialCard(string title, string siteName, string category, string author)
    {
        const int W = 1200, H = 630, Left = 56;
        var bgTop = SKColor.Parse("#0f172a");
        var bgBottom = SKColor.Parse("#1e293b");
        var accent = SKColor.Parse("#6366f1");
        var muted = SKColor.Parse("#94a3b8");

        using var bitmap = new SKBitmap(new SKImageInfo(W, H, SKColorType.Rgba8888, SKAlphaType.Premul));
        using var canvas = new SKCanvas(bitmap);

        using (var shader = SKShader.CreateLinearGradient(new SKPoint(0, 0), new SKPoint(0, H), new[] { bgTop, bgBottom }, SKShaderTileMode.Clamp))
        using (var bg = new SKPaint { Shader = shader })
            canvas.DrawRect(0, 0, W, H, bg);

        using var accentPaint = new SKPaint { Color = accent, IsAntialias = true };
        canvas.DrawRect(0, 0, 8, H, accentPaint);

        var (regular, bold) = Fonts.Value;
        using var siteFont = new SKFont(bold, 28) { Edging = SKFontEdging.Antialias };
        using var labelFont = new SKFont(regular, 26) { Edging = SKFontEdging.Antialias };
        using var titleFont = new SKFont(bold, 58) { Edging = SKFontEdging.Antialias };
        using var white = new SKPaint { Color = SKColors.White, IsAntialias = true };
        using var mutedPaint = new SKPaint { Color = muted, IsAntialias = true };

        // Text is placed by its top edge, as the previous card was: the baseline is one ascent below.
        void Line(string text, float top, SKFont font, SKPaint paint) =>
            canvas.DrawText(text, Left, top - font.Metrics.Ascent, SKTextAlign.Left, font, paint);

        foreach (var (line, i) in Wrap(siteName, siteFont, W - 120).Take(1).Select((l, i) => (l, i))) Line(line, 52, siteFont, white);
        if (!string.IsNullOrEmpty(category)) Line(category.ToUpperInvariant(), 106, labelFont, accentPaint);

        var displayTitle = title.Length > 120 ? title[..117] + "…" : title;
        var top = string.IsNullOrEmpty(category) ? 160f : 190f;
        var lineHeight = titleFont.Size * 1.2f;
        foreach (var line in Wrap(displayTitle, titleFont, W - 112).Take(5))
        {
            Line(line, top, titleFont, white);
            top += lineHeight;
        }

        canvas.DrawRect(Left, H - 90, 60, 3, accentPaint);
        if (!string.IsNullOrEmpty(author)) Line(author, H - 72, labelFont, mutedPaint);

        canvas.Flush();
        using var image = SKImage.FromBitmap(bitmap);
        using var png = image.Encode(SKEncodedImageFormat.Png, 100);
        return png.ToArray();
    }

    /// <summary>Greedy word wrap to a pixel width; a single word wider than the line is broken by characters.</summary>
    internal static IEnumerable<string> Wrap(string text, SKFont font, float maxWidth)
    {
        var line = "";
        foreach (var word in (text ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = line.Length == 0 ? word : line + " " + word;
            if (font.MeasureText(candidate) <= maxWidth) { line = candidate; continue; }
            if (line.Length > 0) { yield return line; line = ""; }
            var rest = word;
            while (font.MeasureText(rest) > maxWidth && rest.Length > 1)
            {
                var n = rest.Length - 1;
                while (n > 1 && font.MeasureText(rest[..n]) > maxWidth) n--;
                yield return rest[..n];
                rest = rest[n..];
            }
            line = rest;
        }
        if (line.Length > 0) yield return line;
    }
}

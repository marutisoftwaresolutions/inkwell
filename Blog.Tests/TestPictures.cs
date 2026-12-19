using SkiaSharp;

namespace Blog.Tests;

/// <summary>
/// Small pictures made on the fly for tests. Tests may use SkiaSharp directly; the application may not
/// (only Blog.Web/Services/Imaging/ImageEngine.cs names it, see <see cref="ImageEngineTests"/>).
/// </summary>
internal static class TestPictures
{
    public static byte[] Make(int width, int height, SKEncodedImageFormat format, SKColor? colour = null)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
        bitmap.Erase(colour ?? new SKColor(30, 90, 160));
        return Encode(bitmap, format);
    }

    public static byte[] Png(int width, int height, SKColor? colour = null) => Make(width, height, SKEncodedImageFormat.Png, colour);
    public static byte[] Jpeg(int width, int height, SKColor? colour = null) => Make(width, height, SKEncodedImageFormat.Jpeg, colour);
    public static byte[] Webp(int width, int height, SKColor? colour = null) => Make(width, height, SKEncodedImageFormat.Webp, colour);

    public static byte[] Encode(SKBitmap bitmap, SKEncodedImageFormat format)
    {
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(format, 90);
        return data.ToArray();
    }

    /// <summary>Width and height of an encoded picture as stored (no orientation applied).</summary>
    public static (int Width, int Height) Size(byte[] bytes)
    {
        using var codec = SKCodec.Create(SKData.CreateCopy(bytes));
        return (codec.Info.Width, codec.Info.Height);
    }

    public static (int Width, int Height) Size(string path) => Size(File.ReadAllBytes(path));

    public static SKBitmap Decode(byte[] bytes) => SKBitmap.Decode(bytes);

    /// <summary>
    /// A JPEG whose stored pixels are left half red, right half blue, with an EXIF orientation tag inserted
    /// right after the start-of-image marker.
    /// </summary>
    public static byte[] JpegWithOrientation(int width, int height, ushort orientation)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(SKColors.Blue);
            using var red = new SKPaint { Color = SKColors.Red };
            canvas.DrawRect(0, 0, width / 2f, height, red);
        }
        var jpeg = Encode(bitmap, SKEncodedImageFormat.Jpeg);

        // APP1: "Exif\0\0", big-endian TIFF header, one IFD with one SHORT entry (0x0112 Orientation), no next IFD.
        var exif = new List<byte> { 0xFF, 0xE1, 0x00, 0x22 };
        exif.AddRange("Exif\0\0"u8.ToArray());
        exif.AddRange(new byte[] { 0x4D, 0x4D, 0x00, 0x2A, 0x00, 0x00, 0x00, 0x08 });
        exif.AddRange(new byte[] { 0x00, 0x01 });
        exif.AddRange(new byte[] { 0x01, 0x12, 0x00, 0x03, 0x00, 0x00, 0x00, 0x01, (byte)(orientation >> 8), (byte)orientation, 0x00, 0x00 });
        exif.AddRange(new byte[] { 0x00, 0x00, 0x00, 0x00 });
        return jpeg.Take(2).Concat(exif).Concat(jpeg.Skip(2)).ToArray();
    }

    /// <summary>A 1 x 1 GIF with <paramref name="frames"/> frames.</summary>
    public static byte[] AnimatedGif(int frames = 2)
    {
        var gif = new List<byte>();
        gif.AddRange("GIF89a"u8.ToArray());
        gif.AddRange(new byte[] { 0x01, 0x00, 0x01, 0x00, 0x80, 0x00, 0x00 });            // 1x1, 2-colour global table
        gif.AddRange(new byte[] { 0x00, 0x00, 0x00, 0xFF, 0xFF, 0xFF });                  // black, white
        gif.AddRange(new byte[] { 0x21, 0xFF, 0x0B });                                    // loop forever
        gif.AddRange("NETSCAPE2.0"u8.ToArray());
        gif.AddRange(new byte[] { 0x03, 0x01, 0x00, 0x00, 0x00 });
        for (var i = 0; i < frames; i++)
        {
            gif.AddRange(new byte[] { 0x21, 0xF9, 0x04, 0x00, 0x0A, 0x00, 0x00, 0x00 }); // 0.1 s per frame
            gif.AddRange(new byte[] { 0x2C, 0x00, 0x00, 0x00, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00 });
            gif.AddRange(new byte[] { 0x02, 0x02, 0x44, 0x01, 0x00 });
        }
        gif.Add(0x3B);
        return gif.ToArray();
    }
}

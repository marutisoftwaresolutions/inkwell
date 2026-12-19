using Blog.Web.Services.Imaging;

namespace Blog.Web.Services;

/// <summary>A picture that is small as a file but too large once decoded. Refused before any decoding.</summary>
public sealed class ImageTooLargeException : Exception
{
    public ImageTooLargeException(string message) : base(message) { }
}

/// <summary>A file sent as a JPG, PNG, GIF or WebP picture whose bytes are not one. Refused before it is stored.</summary>
public sealed class NotAPictureException : Exception
{
    public const string Text = "That file is not a picture this site can read. Upload a JPG, PNG, GIF or WebP image, or send other files under their own type.";
    public NotAPictureException() : base(Text) { }
}

/// <summary>
/// The upload size limit bounds the file, not the picture: a one-megabyte PNG can declare tens of
/// thousands of pixels a side and need gigabytes to decode. This reads only the header
/// (<see cref="ImageEngine.Identify(byte[])"/>) and refuses a picture above <see cref="MaxPixels"/> or
/// <see cref="MaxFrames"/> before anything decodes it. Every place that decodes an uploaded picture
/// asks here first: upload, replace, crop and the responsive copies.
/// </summary>
public static class ImageGuard
{
    /// <summary>40 megapixels: above any camera phone, far below what exhausts memory (about 160 MB decoded).</summary>
    public const long MaxPixels = 40_000_000;
    /// <summary>Frames in an animated picture.</summary>
    public const int MaxFrames = 200;

    public const string Message = "That picture is too large to process. Resize it to under 40 megapixels (for example 7000 × 5000) and try again.";

    /// <summary>Whether a picture of this size may be decoded. Pure, so the limit itself is testable.</summary>
    public static bool Allows(int width, int height, int frames) =>
        width > 0 && height > 0 && (long)width * height <= MaxPixels && frames <= MaxFrames;

    /// <summary>Throws <see cref="ImageTooLargeException"/> for a picture over the limit. Bytes that are not a readable picture pass: the decoder reports those in its own way.</summary>
    public static void Check(byte[] bytes) => Require(ImageEngine.Identify(bytes), bytes);

    /// <summary>
    /// Whether the bytes open with the signature of a PNG, JPEG, GIF or WebP file. The signature and not the decoder's
    /// verdict, so an unusual but genuine picture the decoder cannot read is still stored as it always was, while text
    /// renamed to .png is not.
    /// </summary>
    public static bool IsPicture(byte[] bytes) =>
        bytes is { Length: >= 12 } && ImageEngine.Sniff(bytes) is PictureFormat.Png or PictureFormat.Jpeg or PictureFormat.Gif or PictureFormat.Webp;

    public static void Check(string path)
    {
        var head = new byte[32];
        int read;
        using (var fs = File.OpenRead(path)) read = fs.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
        Require(ImageEngine.Identify(path), head[..read]);
    }

    private static void Require(PictureHeader? info, ReadOnlySpan<byte> head)
    {
        if (info is null)
        {
            // The library could not read the header. If the header still declares an oversized picture, say so.
            if (ImageEngine.DeclaredSize(head) is { } declared && !Allows(declared.Width, declared.Height, 1))
                throw new ImageTooLargeException(Message);
            return;
        }
        if (!Allows(info.Width, info.Height, info.Frames))
            throw new ImageTooLargeException(Message);
    }
}

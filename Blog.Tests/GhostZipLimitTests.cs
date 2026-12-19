using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Blog.Web.Controllers;
using Blog.Web.Services.Import;
using Xunit;

namespace Blog.Tests;

/// <summary>
/// A Ghost export inside a ZIP is held to the upload limit once unpacked, and is parsed straight from the archive.
/// Until 2026-12-13 the JSON entry was copied into memory whole with no limit: a 700 KB ZIP holding 700 MB of
/// JSON took the process to 2.4 GB (measured on dev), and the configure page repeated it on every view.
/// </summary>
public class GhostZipLimitTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "inkwell-ghostzip-" + Guid.NewGuid().ToString("N"));
    public GhostZipLimitTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private const string Head = """{"db":[{"meta":{"version":"5.0"},"data":{"posts":[],"tags":[],"users":[]}}""";

    /// <summary>A ZIP whose one JSON entry is a valid Ghost export padded with <paramref name="padding"/> spaces.</summary>
    private string Zip(int padding)
    {
        var path = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".zip");
        using var fs = File.Create(path);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create);
        using var s = zip.CreateEntry("export.ghost.json").Open();
        s.Write(Encoding.UTF8.GetBytes(Head));
        s.Write(Enumerable.Repeat((byte)' ', padding).ToArray());
        s.Write("]}"u8);
        return path;
    }

    [Fact]
    public void A_json_entry_within_the_limit_is_read()
    {
        using var doc = GhostImporter.LoadDocument(Zip(1000), maxJsonBytes: 10_000);
        Assert.True(doc.RootElement.TryGetProperty("db", out _));
    }

    [Fact]
    public void A_json_entry_over_the_limit_is_refused_with_a_message_the_operator_can_act_on()
    {
        var ex = Assert.Throws<InvalidDataException>(() => GhostImporter.LoadDocument(Zip(20_000), maxJsonBytes: 10_000));
        Assert.Contains("larger than", ex.Message);
        Assert.Contains("once unpacked", ex.Message);
    }

    [Fact]
    public void A_header_that_understates_the_size_does_not_get_past_the_limit()
    {
        // Rewrite both size fields (local header and central directory) to claim 10 bytes, as a hostile archive
        // could. The declared-size check then passes, so only the counted read stands between it and memory.
        var path = Zip(20_000);
        var bytes = File.ReadAllBytes(path);
        var real = BitConverter.GetBytes((uint)(Head.Length + 20_000 + 2));
        var fake = BitConverter.GetBytes(10u);
        var patched = 0;
        for (var i = 0; i + 4 <= bytes.Length; i++)
            if (bytes.AsSpan(i, 4).SequenceEqual(real)) { fake.CopyTo(bytes, i); patched++; }
        Assert.True(patched >= 2, "both size fields should be found and rewritten");
        File.WriteAllBytes(path, bytes);

        using (var zip = ZipFile.OpenRead(path)) Assert.Equal(10, zip.Entries[0].Length);   // the lie is believed by the header

        // Whatever the archive reader does with the lie, the outcome is a refusal, never 20 KB parsed past a 10 KB limit.
        var ex = Record.Exception(() => GhostImporter.LoadDocument(path, maxJsonBytes: 10_000).Dispose());
        Assert.True(ex is InvalidDataException or JsonException, $"expected a refusal, got {ex?.GetType().Name ?? "success"}");
    }

    [Fact]
    public void The_counting_stream_stops_at_its_limit_and_passes_reads_below_it()
    {
        using var under = new LimitedReadStream(new MemoryStream(new byte[100]), 100, () => new InvalidDataException("over"));
        Assert.Equal(100, under.Read(new byte[200], 0, 200));

        using var over = new LimitedReadStream(new MemoryStream(new byte[101]), 100, () => new InvalidDataException("over"));
        Assert.Equal("over", Assert.Throws<InvalidDataException>(() => over.Read(new byte[200], 0, 200)).Message);
    }

    [Fact]
    public void The_unpacked_limit_is_the_upload_limit_and_the_upload_action_uses_the_constant()
    {
        Assert.Equal(ImportController.MaxUploadBytes, GhostImporter.MaxJsonBytes);
        Assert.Equal(500L * 1024 * 1024, ImportController.MaxUploadBytes);
        var src = File.ReadAllText(Path.Combine(RepoRoot(), "Blog.Web", "Controllers", "ImportController.cs"));
        Assert.Contains("[RequestSizeLimit(MaxUploadBytes)]", src);
        Assert.Contains("MultipartBodyLengthLimit = MaxUploadBytes", src);
        // Neither importer path keeps the old whole-entry copy.
        var ghost = File.ReadAllText(Path.Combine(RepoRoot(), "Blog.Web", "Services", "Import", "GhostImporter.cs"));
        Assert.DoesNotContain("new MemoryStream()", ghost);
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Directory.Build.props")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return dir!.FullName;
    }
}

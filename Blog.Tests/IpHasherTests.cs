using System.Security.Cryptography;
using System.Text;
using Blog.Web.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Blog.Tests;

/// <summary>
/// Reader IPs were SHA-256(ip + a salt that was the same in every copy of the source), so they were
/// reversible by anyone. These pin the per-install keyed hash that replaced it.
/// </summary>
public class IpHasherTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "inkwell-iphash-" + Guid.NewGuid().ToString("N"));

    public IpHasherTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* temp folder */ }
    }

    private IpHasher Install(string name)
    {
        var dir = Path.Combine(_root, name);
        Directory.CreateDirectory(dir);
        var provider = DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(dir, "keys")));
        return new IpHasher(dir, provider, NullLogger<IpHasher>.Instance);
    }

    [Fact]
    public void The_same_address_hashes_the_same_within_an_install_and_across_restarts()
    {
        var first = Install("a").Hash("203.0.113.7");
        var afterRestart = Install("a").Hash("203.0.113.7");

        Assert.Equal(64, first.Length);
        Assert.Matches("^[0-9a-f]{64}$", first);
        Assert.Equal(first, afterRestart);
        Assert.True(File.Exists(Path.Combine(_root, "a", IpHasher.FileName)));
    }

    [Fact]
    public void Two_installs_hash_the_same_address_differently()
    {
        Assert.NotEqual(Install("a").Hash("203.0.113.7"), Install("b").Hash("203.0.113.7"));
    }

    [Fact]
    public void The_stored_secret_is_not_in_clear_and_the_old_public_salt_is_gone()
    {
        var hasher = Install("a");
        var hash = hasher.Hash("203.0.113.7");

        var legacy = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("203.0.113.7" + "pv-salt"))).ToLowerInvariant();
        Assert.NotEqual(legacy, hash);

        var stored = File.ReadAllText(Path.Combine(_root, "a", IpHasher.FileName));
        Assert.False(stored.Length == 44 && stored.EndsWith('='), "The secret must be Data-Protection-encrypted, not bare base64.");
    }

    [Fact]
    public void An_unwritable_location_still_hashes_and_never_throws()
    {
        var missing = Path.Combine(_root, "does", "not", "exist");
        var hasher = new IpHasher(missing, new EphemeralDataProtectionProvider(), NullLogger<IpHasher>.Instance);

        Assert.Matches("^[0-9a-f]{64}$", hasher.Hash("203.0.113.7"));
        Assert.Equal("", hasher.Hash(""));
    }

    // Startup sets the keys path to null when the configured folder cannot be written (Program.cs).
    // The hasher then threw from its constructor, and because it is injected into the page-view beacon
    // and the public forms controller, every POST /pv and every form post answered 500.
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void No_key_folder_at_all_still_constructs_and_hashes(string? directory)
    {
        var hasher = new IpHasher(directory, new EphemeralDataProtectionProvider(), NullLogger<IpHasher>.Instance);

        var first = hasher.Hash("203.0.113.7");
        Assert.Matches("^[0-9a-f]{64}$", first);
        Assert.Equal(first, hasher.Hash("203.0.113.7"));          // stable for the life of the process
        Assert.NotEqual(first, hasher.Hash("203.0.113.8"));
        Assert.Equal("", hasher.Hash(""));
    }

    [Fact]
    public void Startup_hands_the_hasher_the_same_nullable_path_it_clears_on_failure()
    {
        // Guards the wiring, not the class: if Program.cs stops passing keysPath (the variable the
        // catch block nulls), this test must be revisited together with the fallback above.
        var program = File.ReadAllText(Path.Combine(RepoRoot(), "Blog.Web", "Program.cs"));
        Assert.Contains("keysPath = null;", program);
        Assert.Contains("new Blog.Web.Services.IpHasher(keysPath,", program);
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Blog.slnx"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }

    [Fact]
    public void A_secret_the_key_ring_cannot_read_is_replaced_not_fatal()
    {
        Install("a").Hash("203.0.113.7");
        File.WriteAllText(Path.Combine(_root, "a", IpHasher.FileName), "not-a-protected-payload");

        Assert.Matches("^[0-9a-f]{64}$", Install("a").Hash("203.0.113.7"));
    }
}

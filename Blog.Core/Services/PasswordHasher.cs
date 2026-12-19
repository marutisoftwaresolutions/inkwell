using System.Security.Cryptography;
using System.Text;

namespace Blog.Core.Services;

/// <summary>
/// The one password hash in Inkwell: PBKDF2-HMAC-SHA256, 16-byte salt, 32-byte key.
/// <para>
/// Format written now: <c>pbkdf2$&lt;iterations&gt;$&lt;salt&gt;$&lt;hash&gt;</c>. The older three-part
/// <c>pbkdf2$&lt;salt&gt;$&lt;hash&gt;</c> (100,000 iterations, written by every release up to 1.1.0) is still
/// verified, and <see cref="NeedsRehash"/> tells the sign-in path to replace it with the stronger form
/// while the plain password is in hand. No user has to reset anything.
/// </para>
/// </summary>
public static class PasswordHasher
{
    /// <summary>Iterations for new hashes (OWASP's 2023 figure for PBKDF2-HMAC-SHA256).</summary>
    public const int Iterations = 600_000;

    /// <summary>Iterations implied by the legacy three-part format.</summary>
    public const int LegacyIterations = 100_000;

    // Bounds for a stored iteration count, so a tampered row cannot make a sign-in spin for minutes.
    private const int MinIterations = 10_000;
    private const int MaxIterations = 5_000_000;

    public static string Hash(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Derive(password, salt, Iterations);
        return $"pbkdf2${Iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    public static bool Verify(string password, string? stored)
    {
        if (string.IsNullOrEmpty(password) || !TryParse(stored, out var iterations, out var salt, out var expected))
            return false;
        try
        {
            var computed = Derive(password, salt, iterations);
            return CryptographicOperations.FixedTimeEquals(computed, expected);
        }
        catch { return false; }
    }

    // A real hash of a random password, made once: checking a password against it costs the same as checking a real
    // account's, so a sign-in for an address that has no account takes as long as one for an address that does.
    private static readonly Lazy<string> Dummy = new(() => Hash(Convert.ToBase64String(RandomNumberGenerator.GetBytes(24))));

    /// <summary>
    /// Verify, but against a stand-in hash when there is no account (<paramref name="stored"/> null), so the time
    /// taken does not tell a caller whether the address is registered. Always false when there is no account.
    /// </summary>
    public static bool VerifyOrSpendEqualTime(string password, string? stored)
    {
        if (stored is null)
        {
            Verify(password ?? "", Dummy.Value);
            return false;
        }
        return Verify(password, stored);
    }

    /// <summary>True when a stored hash is valid but weaker than the current format.</summary>
    public static bool NeedsRehash(string? stored) =>
        TryParse(stored, out var iterations, out _, out _) && iterations < Iterations;

    private static byte[] Derive(string password, byte[] salt, int iterations) =>
        Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, iterations, HashAlgorithmName.SHA256, 32);

    private static bool TryParse(string? stored, out int iterations, out byte[] salt, out byte[] hash)
    {
        iterations = 0; salt = []; hash = [];
        if (string.IsNullOrEmpty(stored)) return false;
        var parts = stored.Split('$');
        try
        {
            if (parts.Length == 3 && parts[0] == "pbkdf2")
            {
                iterations = LegacyIterations;
                salt = Convert.FromBase64String(parts[1]);
                hash = Convert.FromBase64String(parts[2]);
            }
            else if (parts.Length == 4 && parts[0] == "pbkdf2"
                     && int.TryParse(parts[1], System.Globalization.NumberStyles.None,
                                     System.Globalization.CultureInfo.InvariantCulture, out iterations)
                     && iterations is >= MinIterations and <= MaxIterations)
            {
                salt = Convert.FromBase64String(parts[2]);
                hash = Convert.FromBase64String(parts[3]);
            }
            else return false;
        }
        catch (FormatException) { return false; }
        return salt.Length >= 16 && hash.Length == 32;
    }
}

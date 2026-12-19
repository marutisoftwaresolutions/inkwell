namespace Blog.Core.Services;

/// <summary>
/// What a single Desk sign-in carries and how long it may live. The sign-in cookie is stateless, so on its own
/// "Sign out" only deleted the browser's copy: a copied cookie stayed valid, and because each use renews it, it never
/// expired while someone kept using it (E2E + VAPT pass, 2026-12-13). Each sign-in now gets an id, "Sign out" records
/// that id as ended, and no sign-in outlives <see cref="MaxAge"/>, so the record of ended sessions can be pruned.
/// </summary>
public static class DeskSessionRules
{
    /// <summary>The claim that names one sign-in (a random GUID), stable while the cookie is renewed.</summary>
    public const string SessionIdClaim = "inkwell:sid";

    /// <summary>The claim holding when that sign-in happened, in Unix seconds. Renewal keeps it, unlike the ticket's own issue time.</summary>
    public const string SignedInClaim = "inkwell:signed-in";

    /// <summary>The longest a sign-in lasts, however often it is used. After it, the person signs in again.</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromDays(30);

    /// <summary>How long an ended session is remembered: past <see cref="MaxAge"/> its cookie is refused anyway.</summary>
    public static readonly TimeSpan KeepEndedFor = MaxAge + TimeSpan.FromDays(1);

    /// <summary>The session id in a claim value, or null for a missing or malformed one (a cookie from before this change).</summary>
    public static Guid? SessionId(string? claimValue) =>
        Guid.TryParse(claimValue, out var id) && id != Guid.Empty ? id : null;

    /// <summary>
    /// True when the sign-in is older than <see cref="MaxAge"/>, or claims a time in the future. A cookie without the claim
    /// (issued before this change) is not judged here; it keeps its normal sliding expiry.
    /// </summary>
    public static bool IsPastMaxAge(string? signedInClaimValue, DateTime nowUtc)
    {
        if (!long.TryParse(signedInClaimValue, out var seconds)) return false;
        DateTime signedIn;
        try { signedIn = DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime; }
        catch (ArgumentOutOfRangeException) { return true; }
        return signedIn > nowUtc.AddMinutes(5) || nowUtc - signedIn >= MaxAge;
    }

    /// <summary>The claim value for a sign-in happening now.</summary>
    public static string SignedInValue(DateTime nowUtc) => new DateTimeOffset(nowUtc, TimeSpan.Zero).ToUnixTimeSeconds().ToString();
}

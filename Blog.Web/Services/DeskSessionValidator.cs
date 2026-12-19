using System.Security.Claims;
using Blog.Core.Interfaces;
using Blog.Core.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Extensions.Caching.Memory;

namespace Blog.Web.Services;

/// <summary>
/// Checks that the account behind a Desk sign-in cookie can still sign in. A cookie lasts up to seven days; without
/// this, a deleted or disabled user kept the Desk until it expired, and a session for an account missing from the
/// database (after a restore or a database swap) reached screens that write under that id and failed with a 500
/// (the <c>/admin/theme</c> foreign-key error). Authentication fails closed (Security rule): a missing or disabled
/// account is signed out. The answer is cached for a minute per user, so a busy Desk costs one read a minute, and
/// <see cref="Forget"/> clears it the moment an admin disables or deletes someone.
/// Each sign-in is also checked on its own (DeskSessionRules): one ended with "Sign out" is refused, so a copied cookie
/// dies with it, and none outlives the maximum age however often it is renewed.
/// </summary>
public static class DeskSessionValidator
{
    private static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(1);
    private static string Key(Guid userId) => "desk-session:" + userId.ToString("N");
    private static string EndedKey(Guid sessionId) => "desk-ended:" + sessionId.ToString("N");

    public static async Task ValidateAsync(CookieValidatePrincipalContext ctx)
    {
        if (!Guid.TryParse(ctx.Principal?.FindFirstValue(ClaimTypes.NameIdentifier), out var userId))
        {
            ctx.RejectPrincipal();
            await ctx.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return;
        }

        if (DeskSessionRules.IsPastMaxAge(ctx.Principal?.FindFirstValue(DeskSessionRules.SignedInClaim), DateTime.UtcNow))
        {
            ctx.RejectPrincipal();
            await ctx.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return;
        }

        var cache = ctx.HttpContext.RequestServices.GetRequiredService<IMemoryCache>();
        // What is cached is the account's cut-off, not a yes: each cookie is still compared with it, so a session
        // ended by "Sign out everywhere" or a password change is refused even while another one is valid.
        if (cache.TryGetValue(Key(userId), out DateTime cachedCutOff))
        {
            if (!IssuedBefore(ctx, cachedCutOff)) { await RefuseIfEndedAsync(ctx, cache); return; }
            ctx.RejectPrincipal();
            await ctx.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return;
        }

        bool canSignIn;
        DateTime cutOff = DateTime.MinValue;
        try
        {
            var user = await ctx.HttpContext.RequestServices.GetRequiredService<IUserRepository>().GetByIdAsync(userId);
            canSignIn = user is { IsActive: true };
            cutOff = user?.SessionsValidFrom ?? DateTime.MinValue;
        }
        catch
        {
            // The account could not be checked (database unreachable): refuse this request, keep the cookie, so the
            // operator is not signed out by an outage.
            ctx.RejectPrincipal();
            return;
        }

        if (canSignIn)
        {
            cache.Set(Key(userId), cutOff, CacheFor);
            if (!IssuedBefore(ctx, cutOff)) { await RefuseIfEndedAsync(ctx, cache); return; }
        }
        ctx.RejectPrincipal();
        await ctx.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    }

    /// <summary>
    /// Refuses a cookie whose sign-in was ended with "Sign out". A cookie from before session ids has none and passes.
    /// The answer is cached for a minute per session; <see cref="MarkEnded"/> sets it at once on this server.
    /// </summary>
    private static async Task RefuseIfEndedAsync(CookieValidatePrincipalContext ctx, IMemoryCache cache)
    {
        if (DeskSessionRules.SessionId(ctx.Principal?.FindFirstValue(DeskSessionRules.SessionIdClaim)) is not { } sessionId) return;
        if (!cache.TryGetValue(EndedKey(sessionId), out bool ended))
        {
            try { ended = await ctx.HttpContext.RequestServices.GetRequiredService<IEndedSessionRepository>().IsEndedAsync(sessionId); }
            catch
            {
                // Could not check (database unreachable): refuse this request but keep the cookie, as above.
                ctx.RejectPrincipal();
                return;
            }
            cache.Set(EndedKey(sessionId), ended, CacheFor);
        }
        if (!ended) return;
        ctx.RejectPrincipal();
        await ctx.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    }

    /// <summary>Makes this server refuse the session at once, after "Sign out" has recorded it as ended.</summary>
    public static void MarkEnded(IMemoryCache cache, Guid sessionId) => cache.Set(EndedKey(sessionId), true, CacheFor);

    /// <summary>True when this cookie was issued before the account's cut-off (compared to the second, as the ticket stores it).</summary>
    private static bool IssuedBefore(CookieValidatePrincipalContext ctx, DateTime cutOffUtc) =>
        cutOffUtc != DateTime.MinValue && (ctx.Properties.IssuedUtc is not { } issued || issued.UtcDateTime < cutOffUtc);

    /// <summary>The moment to store as a cut-off: now, to the whole second, so the session signed in right after it is kept.</summary>
    public static DateTime CutOffNow() { var n = DateTime.UtcNow; return new DateTime(n.Year, n.Month, n.Day, n.Hour, n.Minute, n.Second, DateTimeKind.Utc); }

    /// <summary>Makes the next request re-check this user: called when an account is disabled or deleted.</summary>
    public static void Forget(IMemoryCache cache, Guid userId) => cache.Remove(Key(userId));
}

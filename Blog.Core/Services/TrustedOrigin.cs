namespace Blog.Core.Services;

/// <summary>
/// The address an emailed link may be built on. A request names its own host in a header the sender
/// controls, so a link built from it can be aimed anywhere: post "forgot password" for the admin's
/// address with <c>Host: evil.example</c> and the site mails the admin a genuine reset token on the
/// attacker's domain. The request's host is therefore used only when something has already vouched
/// for it:
/// <list type="bullet">
/// <item><c>CanonicalHost</c> is set: the link uses it, and every request on another host is redirected
/// before it reaches a controller.</item>
/// <item><c>AllowedHosts</c> names the site's hosts: the framework refuses any other Host header.</item>
/// <item>The Development environment, where the address is the developer's own machine.</item>
/// </list>
/// Otherwise there is no address to trust and the mail is not sent. Pure.
/// </summary>
public static class TrustedOrigin
{
    /// <summary>The origin (scheme and host, no trailing slash) to build an emailed link on, or null when none can be trusted.</summary>
    public static string? Resolve(bool isDevelopment, string? canonicalHost, string? allowedHosts, string scheme, string host)
    {
        if (!isDevelopment && !string.IsNullOrWhiteSpace(canonicalHost))
            return PasswordResetTokens.ResolveLinkBase(canonicalHost, scheme, host);
        if (string.IsNullOrWhiteSpace(host)) return null;
        if (isDevelopment || HostsAreRestricted(allowedHosts))
            return PasswordResetTokens.ResolveLinkBase(null, scheme, host);
        return null;
    }

    /// <summary>
    /// True when <c>AllowedHosts</c> limits which Host headers are accepted. Empty, <c>*</c>, or a list
    /// with <c>*</c> in it accepts everything; <c>example.com;*.example.com</c> is a restriction.
    /// </summary>
    public static bool HostsAreRestricted(string? allowedHosts)
    {
        var entries = (allowedHosts ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return entries.Length > 0 && !entries.Contains("*");
    }

    /// <summary>What to tell the operator on the Dashboard, or null when emailed links have an address to use.</summary>
    public static string? Problem(bool isDevelopment, string? canonicalHost, string? allowedHosts) =>
        isDevelopment || !string.IsNullOrWhiteSpace(canonicalHost) || HostsAreRestricted(allowedHosts)
            ? null
            : "This site has not been told its own address, so emails that carry a link are switched off: password reset, " +
              "newsletter sign-up confirmation and new-comment notices. Set CanonicalHost in appsettings to the site's host " +
              "(for example www.example.com), or set AllowedHosts to the host names the site answers on. Without one of them " +
              "a forged request could make the site mail a real reset link that points at someone else's domain.";
}

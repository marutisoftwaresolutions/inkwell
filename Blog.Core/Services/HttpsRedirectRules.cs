using System.Net;

namespace Blog.Core.Services;

/// <summary>
/// Where a plain-HTTP request is sent when <c>Security:HttpsRedirect</c> is on (E2E + VAPT pass, 2026-12-13: the app had no
/// redirect of its own and left it to IIS or the proxy). Pure, so the exemptions are tested without a server.
/// <list type="bullet">
/// <item>GET and HEAD get <c>301</c> (permanent, what search engines expect); any other method gets <c>308</c>, which
/// keeps the method and body instead of turning a POST into a GET.</item>
/// <item>Exempt: requests already on HTTPS; <c>/health/*</c> (container and uptime probes call over plain HTTP inside
/// the network); <c>/.well-known/acme-challenge/*</c> (Let's Encrypt HTTP validation must answer on port 80);
/// loopback hosts, so a probe or a developer on the machine itself is never bounced.</item>
/// </list>
/// </summary>
public static class HttpsRedirectRules
{
    public const int Permanent = 301;
    public const int PermanentKeepMethod = 308;

    /// <summary>The redirect for this request, or null when it is served as it is.</summary>
    /// <param name="host">The host name from the request, without the port (IPv6 in brackets).</param>
    /// <param name="httpsPort">The public HTTPS port; null or 443 leaves the port out of the address.</param>
    public static (string Location, int Status)? Redirect(bool isHttps, string method, string? host, string? pathBase,
        string? path, string? query, int? httpsPort)
    {
        if (isHttps || string.IsNullOrWhiteSpace(host) || IsLoopback(host)) return null;
        var p = path ?? "";
        if (p.StartsWith("/health/", StringComparison.OrdinalIgnoreCase)
            || p.StartsWith("/.well-known/acme-challenge/", StringComparison.OrdinalIgnoreCase)) return null;

        var port = httpsPort is null or 443 ? "" : ":" + httpsPort;
        var location = $"https://{host}{port}{pathBase}{p}{query}";
        var safe = IsSafeMethod(method);
        return (location, safe ? Permanent : PermanentKeepMethod);
    }

    private static bool IsSafeMethod(string method) =>
        string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase) || string.Equals(method, "HEAD", StringComparison.OrdinalIgnoreCase);

    /// <summary>localhost, *.localhost, or a loopback address (127.0.0.0/8, ::1).</summary>
    public static bool IsLoopback(string host)
    {
        var h = host.Trim().TrimStart('[').TrimEnd(']');
        if (h.Equals("localhost", StringComparison.OrdinalIgnoreCase) || h.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)) return true;
        return IPAddress.TryParse(h, out var ip) && IPAddress.IsLoopback(ip);
    }
}

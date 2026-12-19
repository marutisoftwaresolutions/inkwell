using Blog.Core.Services;

namespace Blog.Web.Middleware;

/// <summary>
/// Sends plain-HTTP requests to the same address on HTTPS when <c>Security:HttpsRedirect</c> is true (off by default).
/// The decision is <see cref="HttpsRedirectRules"/>. Off by default because a site behind a proxy or load balancer that
/// ends HTTPS and forwards plain HTTP would loop for ever unless <c>ReverseProxy:TrustForwardedHeaders</c> is also on;
/// such sites usually redirect at the proxy already. <c>Security:HttpsPort</c> names a public HTTPS port other than 443.
/// A site with <c>CanonicalHost</c> set does not need it: that redirect already moves every request to HTTPS on the
/// canonical host. This one is for sites without one (several host names, or none configured); it keeps the host asked for.
/// Runs after the firewall (blocked addresses get nothing) and after the security headers (the redirect carries them).
/// </summary>
public sealed class HttpsRedirectMiddleware
{
    private readonly RequestDelegate _next;
    private readonly int? _httpsPort;

    public HttpsRedirectMiddleware(RequestDelegate next, IConfiguration config)
    {
        _next = next;
        _httpsPort = config.GetValue<int?>("Security:HttpsPort");
    }

    public Task InvokeAsync(HttpContext ctx)
    {
        var r = ctx.Request;
        var target = HttpsRedirectRules.Redirect(r.IsHttps, r.Method, r.Host.Host, r.PathBase.Value, r.Path.Value,
            r.QueryString.Value, _httpsPort);
        if (target is null) return _next(ctx);
        ctx.Response.StatusCode = target.Value.Status;
        ctx.Response.Headers.Location = target.Value.Location;
        return Task.CompletedTask;
    }

    /// <summary>True when the operator switched the redirect on.</summary>
    public static bool Enabled(IConfiguration config) => config.GetValue<bool>("Security:HttpsRedirect");

    /// <summary>
    /// True when the <c>CanonicalHost</c> redirect in Program.cs runs (set, outside Development). It already sends every
    /// request to HTTPS on that host, so this middleware is not added beside it.
    /// </summary>
    public static bool CanonicalRedirectActive(string? canonicalHost, bool isDevelopment) =>
        !string.IsNullOrEmpty(canonicalHost) && !isDevelopment;
}

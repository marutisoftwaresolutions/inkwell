using Blog.Core.Services;

namespace Blog.Web.Services;

/// <summary>
/// The one place an emailed link gets its address (see <see cref="TrustedOrigin"/> for the rule and the
/// reason). Returns null when the request's host cannot be trusted; the caller then does not send the mail.
/// Never write <c>$"{Request.Scheme}://{Request.Host}"</c> into an email: EmailLinkOriginTests fails on it.
/// </summary>
public static class SiteOrigin
{
    public static string? For(HttpContext context) =>
        For(context, context.RequestServices.GetRequiredService<IConfiguration>());

    /// <summary>For a service that already holds the configuration. An environment that cannot be read counts as production.</summary>
    public static string? For(HttpContext context, IConfiguration config)
    {
        var isDevelopment = context.RequestServices?.GetService<IWebHostEnvironment>()?.IsDevelopment() == true;
        var origin = TrustedOrigin.Resolve(isDevelopment, config["CanonicalHost"], config["AllowedHosts"],
            context.Request.Scheme, context.Request.Host.Value ?? string.Empty);
        return origin is null ? null : origin + context.Request.PathBase;
    }
}

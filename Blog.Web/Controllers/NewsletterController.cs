using Blog.Core.Domain;
using Blog.Core.Interfaces;
using Blog.Web.Services;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;

namespace Blog.Web.Controllers;

[Route("newsletter")]
public class NewsletterController : Controller
{
    private readonly IMemberRepository _members;
    private readonly IEmailService _email;
    private readonly ISettingRepository _settings;
    private readonly ITenantContext _tenantContext;
    private readonly IUserRepository _users;
    private readonly ReCaptchaService _recaptcha;
    private readonly IAntiforgery _antiforgery;

    public NewsletterController(IMemberRepository members, IEmailService email,
        ISettingRepository settings, ITenantContext tenantContext, IUserRepository users,
        ReCaptchaService recaptcha, IAntiforgery antiforgery)
    {
        _antiforgery = antiforgery;
        _members = members;
        _email = email;
        _settings = settings;
        _tenantContext = tenantContext;
        _users = users;
        _recaptcha = recaptcha;
    }

    /// <summary>
    /// The sign-up form's anti-forgery token, fetched by its script when the reader presses Subscribe.
    /// The form is rendered without one, so the home page and posts carry no cookie and no
    /// <c>no-store</c>, and a CDN can cache them. This response is never cached (the antiforgery
    /// service marks it <c>no-store</c>).
    /// </summary>
    [HttpGet("token")]
    public IActionResult Token()
    {
        Response.Headers["X-Robots-Tag"] = "noindex";
        return Json(new { token = _antiforgery.GetAndStoreTokens(HttpContext).RequestToken });
    }

    // The anti-forgery check is made here rather than by [ValidateAntiForgeryToken], so that a form
    // posted without a token (no JavaScript, or a page served from a cache) gets a page to finish on
    // instead of a 400. Without a valid token nothing is written.
    [HttpPost("subscribe")]
    [IgnoreAntiforgeryToken]
    public async Task<IActionResult> Subscribe(string email, string? name)
    {
        email = email?.Trim().ToLowerInvariant() ?? string.Empty;
        var isAjax = Request.Headers["X-Requested-With"] == "XMLHttpRequest";

        if (!await _antiforgery.IsRequestValidAsync(HttpContext))
        {
            if (isAjax)
                return BadRequest(new { success = false, message = "The sign-up form has expired. Reload the page and try again." });
            return View("Subscribe", new NewsletterSubscribeViewModel(email, name?.Trim(), null, false));
        }

        IActionResult Fail(string msg)
        {
            if (isAjax) return Json(new { success = false, message = msg });
            return View("Subscribe", new NewsletterSubscribeViewModel(email, name?.Trim(), msg, false));
        }

        IActionResult Ok(string msg)
        {
            if (isAjax) return Json(new { success = true, message = msg });
            return View("Subscribe", new NewsletterSubscribeViewModel(email, name?.Trim(), msg, true));
        }

        if (string.IsNullOrWhiteSpace(email) || !email.Contains('@'))
            return Fail("Please enter a valid email address.");

        // Confirmation links are built on an address the site has been told is its own, never on this
        // request's Host header (see SiteOrigin). With none configured no link can be sent safely.
        var origin = Blog.Web.Services.SiteOrigin.For(HttpContext);
        if (origin is null)
            return Fail("Sign-up by email is not available on this site yet.");

        var limit = HttpContext.RequestServices.GetRequiredService<Blog.Core.Services.SignupLimit>();
        var now = DateTime.UtcNow;
        var address = HttpContext.RequestServices.GetRequiredService<Blog.Web.Services.Security.IpFirewallService>().ResolveClientIp(HttpContext);
        if (!limit.AllowSubmission(address, now))
        {
            Response.StatusCode = StatusCodes.Status429TooManyRequests;
            Response.Headers.RetryAfter = "600";
            return Fail(Blog.Core.Services.SignupLimit.Refusal);
        }

        var captchaToken = Request.Form["g-recaptcha-response"].ToString();
        if (!await _recaptcha.ValidateAsync(captchaToken))
            return Fail("reCAPTCHA verification failed. Please try again.");

        // Every outcome below gives the same reply, so the form cannot be used to learn who is subscribed.
        // Whether a mail is actually sent depends on the member's state and on SignupLimit.MailsPerEmail.
        const string Sent = "Almost there! Check your inbox to confirm your subscription.";
        var existing = await _members.GetByEmailAsync(email);
        // Someone who left, or whose address once bounced, can join again: they confirm afresh, like anyone new.
        // (They used to be told a confirmation "was already sent" and could never return.)
        if (existing is { Status: "unsubscribed" or Blog.Core.Services.SmtpBounce.BouncedStatus })
        {
            if (!limit.AllowMail(existing.Email, now)) return Ok(Sent);
            var token = await _members.RestartAsync(existing.Id);
            var site = (await _settings.GetSettingsAsync(await GetOwnerIdAsync())).SiteName ?? "Blog";
            // To the stored address, not the typed one: the lookup matches look-alike addresses under the
            // database collation, and the link re-subscribes the stored member.
            await _email.SendAsync(existing.Email, existing.Name ?? existing.Email, $"Confirm your subscription to {site}",
                BuildConfirmEmail(site, $"{origin}/newsletter/confirm/{token}", existing.Name));
            return Ok(Sent);
        }
        if (existing != null)
        {
            // Already confirmed: nothing to send. Still waiting: the same link again (it may have been lost),
            // within the per-address mail limit. Either way the reply is the one a new reader gets.
            if (existing.Status != "confirmed" && !string.IsNullOrEmpty(existing.ConfirmToken) && limit.AllowMail(existing.Email, now))
            {
                var site = (await _settings.GetSettingsAsync(await GetOwnerIdAsync())).SiteName ?? "Blog";
                await _email.SendAsync(existing.Email, existing.Name ?? existing.Email, $"Confirm your subscription to {site}",
                    BuildConfirmEmail(site, $"{origin}/newsletter/confirm/{existing.ConfirmToken}", existing.Name));
            }
            return Ok(Sent);
        }

        var member = new Member
        {
            Email = email,
            Name = name?.Trim(),
            Status = "pending",
            Subscribed = false,
            // Which page the form was on (path only), so the owner can see which posts bring subscribers.
            SourcePath = Blog.Core.Services.SignupSource.FromReferer(Request.Headers.Referer.ToString(), Request.Host.Value)
        };
        await _members.CreateAsync(member);
        if (!limit.AllowMail(email, now)) return Ok(Sent);

        var ownerId = await GetOwnerIdAsync();
        var siteSettings = await _settings.GetSettingsAsync(ownerId);
        var confirmUrl = $"{origin}/newsletter/confirm/{member.ConfirmToken}";

        var siteName = siteSettings.SiteName ?? "Blog";
        var html = BuildConfirmEmail(siteName, confirmUrl, name);
        await _email.SendAsync(email, name ?? email, $"Confirm your subscription to {siteName}", html);

        return Ok(Sent);
    }

    [HttpGet("confirm/{token}")]
    public async Task<IActionResult> Confirm(string token)
    {
        var member = await _members.GetByConfirmTokenAsync(token);
        if (member == null)
            return View("NewsletterResult", new NewsletterResultViewModel("Invalid or expired confirmation link.", false));

        if (member.Status == "confirmed")
            return View("NewsletterResult", new NewsletterResultViewModel("You're already confirmed — welcome!", true));

        await _members.ConfirmAsync(member.Id);
        await HttpContext.RequestServices.GetRequiredService<Blog.Web.Services.Webhooks.WebhookPublisher>().SubscriberChangedAsync(HttpContext, member, confirmed: true);

        var ownerId = await GetOwnerIdAsync();
        var siteSettings = await _settings.GetSettingsAsync(ownerId);
        var siteName = siteSettings.SiteName ?? "Blog";
        // The welcome mail carries an unsubscribe link, so it too needs an address the site trusts.
        if (Blog.Web.Services.SiteOrigin.For(HttpContext) is { } origin)
        {
            var unsubUrl = $"{origin}/newsletter/unsubscribe/{member.UnsubscribeToken}";
            var html = BuildWelcomeEmail(siteName, member.Name ?? member.Email, unsubUrl);
            await _email.SendAsync(member.Email, member.Name ?? member.Email, $"Welcome to {siteName}!", html);
        }

        return View("NewsletterResult", new NewsletterResultViewModel($"You're confirmed! Welcome to {siteName}.", true));
    }

    /// <summary>
    /// The link in every newsletter and welcome email. It only asks: mail systems open links to scan them, and a
    /// GET that unsubscribed would remove people who never clicked. The button posts to the action below.
    /// </summary>
    [HttpGet("unsubscribe/{token}")]
    public async Task<IActionResult> Unsubscribe(string token)
    {
        var member = await _members.GetByUnsubscribeTokenAsync(token);
        if (member == null)
            return View("NewsletterResult", new NewsletterResultViewModel("This unsubscribe link is not valid. It may already have been used to leave and rejoin.", false));
        if (member.Status == "unsubscribed")
            return View("NewsletterResult", new NewsletterResultViewModel("You are already unsubscribed. You will not get any more emails.", true));
        Response.Headers["X-Robots-Tag"] = "noindex";
        return View("Unsubscribe", new NewsletterUnsubscribeViewModel(token, member.Email));
    }

    /// <summary>
    /// Unsubscribes. Also the RFC 8058 one-click target of the List-Unsubscribe-Post header, which mail providers
    /// call without cookies, so there is no anti-forgery token: the unguessable token in the address is the proof.
    /// </summary>
    [HttpPost("unsubscribe/{token}")]
    [IgnoreAntiforgeryToken]
    public async Task<IActionResult> UnsubscribeConfirmed(string token)
    {
        var member = await _members.GetByUnsubscribeTokenAsync(token);
        var oneClick = Request.HasFormContentType && Request.Form["List-Unsubscribe"] == "One-Click";
        if (member == null)
            return oneClick ? NotFound() : View("NewsletterResult", new NewsletterResultViewModel("This unsubscribe link is not valid.", false));
        if (member.Status != "unsubscribed")
        {
            await _members.UnsubscribeAsync(member.Id);
            await HttpContext.RequestServices.GetRequiredService<Blog.Web.Services.Webhooks.WebhookPublisher>().SubscriberChangedAsync(HttpContext, member, confirmed: false);
        }
        if (oneClick) return Content("Unsubscribed.", "text/plain");
        return View("NewsletterResult", new NewsletterResultViewModel("You are unsubscribed. You will not get any more emails.", true));
    }

    private async Task<Guid> GetOwnerIdAsync()
    {
        if (_tenantContext.IsCloudMode && _tenantContext.IsResolved)
            return _tenantContext.UserId;
        var admin = await _users.GetFirstAdminAsync();
        return admin?.Id ?? Guid.Empty;
    }

    private static string BuildConfirmEmail(string siteName, string confirmUrl, string? name)
    {
        var greeting = string.IsNullOrEmpty(name) ? "Hi there" : $"Hi {System.Net.WebUtility.HtmlEncode(name)}";   // the name is what the reader typed
        return $"""
            <!DOCTYPE html><html><body style="font-family:sans-serif;max-width:600px;margin:40px auto;color:#111;line-height:1.6">
            <h2 style="margin-bottom:8px">{System.Net.WebUtility.HtmlEncode(siteName)}</h2>
            <p>{greeting},</p>
            <p>Thanks for signing up! Click the button below to confirm your subscription.</p>
            <p style="margin:32px 0">
              <a href="{confirmUrl}" style="background:#111;color:#fff;padding:12px 24px;border-radius:6px;text-decoration:none;font-weight:600">Confirm Subscription</a>
            </p>
            <p style="font-size:13px;color:#666">Or paste this link into your browser:<br><a href="{confirmUrl}">{confirmUrl}</a></p>
            <p style="font-size:12px;color:#6b6b6b;margin-top:40px">If you didn't sign up, you can safely ignore this email.</p>
            </body></html>
            """;
    }

    private static string BuildWelcomeEmail(string siteName, string name, string unsubUrl)
    {
        return $"""
            <!DOCTYPE html><html><body style="font-family:sans-serif;max-width:600px;margin:40px auto;color:#111;line-height:1.6">
            <h2 style="margin-bottom:8px">Welcome to {System.Net.WebUtility.HtmlEncode(siteName)}!</h2>
            <p>Hi {System.Net.WebUtility.HtmlEncode(name)},</p>
            <p>You're now subscribed. You'll get our newsletter whenever we send one.</p>
            <p style="font-size:12px;color:#6b6b6b;margin-top:40px">
              Don't want to hear from us? <a href="{unsubUrl}" style="color:#6b6b6b">Unsubscribe</a>
            </p>
            </body></html>
            """;
    }
}

public record NewsletterResultViewModel(string Message, bool Success);

/// <summary>The sign-up page for a form posted without JavaScript: a confirm step, an error to fix, or the result.</summary>
/// <summary>The unsubscribe confirmation page.</summary>
public record NewsletterUnsubscribeViewModel(string Token, string Email);

public record NewsletterSubscribeViewModel(string Email, string? Name, string? Message, bool Success);

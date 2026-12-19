using Blog.Core.Services;
using Blog.Core.Domain;
using Blog.Core.Interfaces;
using Blog.Web.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;

namespace Blog.Web.Controllers;

[Route("account")]
public class AccountController : Controller
{
    private readonly Blog.Core.Interfaces.IUserRepository _users;
    private readonly Blog.Core.Interfaces.IRoleRepository _roles;
    private readonly AuditService _audit;
    private readonly Blog.Web.Services.Security.IpFirewallService _firewall;
    private readonly Blog.Core.Interfaces.IPasswordResetRepository _resets;
    private readonly Blog.Core.Interfaces.IEmailService _email;
    private readonly Blog.Core.Interfaces.ISettingRepository _settings;
    private readonly Blog.Core.Services.AuthService _auth;
    private readonly Blog.Core.Interfaces.ITenantContext _tenant;
    private readonly IConfiguration _config;
    private readonly IWebHostEnvironment _env;
    private readonly ILogger<AccountController> _log;

    public AccountController(Blog.Core.Interfaces.IUserRepository users, Blog.Core.Interfaces.IRoleRepository roles,
        AuditService audit, Blog.Web.Services.Security.IpFirewallService firewall,
        Blog.Core.Interfaces.IPasswordResetRepository resets, Blog.Core.Interfaces.IEmailService email,
        Blog.Core.Interfaces.ISettingRepository settings, Blog.Core.Services.AuthService auth,
        Blog.Core.Interfaces.ITenantContext tenant, IConfiguration config, IWebHostEnvironment env,
        ILogger<AccountController> log)
    {
        _users = users;
        _roles = roles;
        _audit = audit;
        _firewall = firewall;
        _resets = resets;
        _email = email;
        _settings = settings;
        _auth = auth;
        _tenant = tenant;
        _config = config;
        _env = env;
        _log = log;
    }

    /// <summary>
    /// The owner whose settings blob holds the site name — the same key Admin → Settings writes under:
    /// the resolved tenant in cloud mode, else the first admin. Never <see cref="Guid.Empty"/>, which
    /// holds nothing on a self-hosted install.
    /// </summary>
    private async Task<Guid> ResolveSettingsOwnerAsync()
    {
        if (_tenant.IsCloudMode && _tenant.IsResolved) return _tenant.UserId;
        try { return (await _users.GetFirstAdminAsync())?.Id ?? Guid.Empty; }
        catch { return Guid.Empty; }
    }

    // ── Login ─────────────────────────────────────────────────────────────────

    [HttpGet("login")]
    [HttpGet("")]
    public async Task<IActionResult> Login(string? returnUrl = null)
    {
        if (User.Identity?.IsAuthenticated == true)
            return RedirectToAction("Index", "Dashboard");

        // If no users exist, redirect to registration to claim the admin account
        if (!await _users.AnyUsersExistAsync())
        {
            return RedirectToAction("Register");
        }

        ViewBag.ReturnUrl = returnUrl;
        return View();
    }

    [HttpPost("login")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Login(string email, string password, string? returnUrl = null)
    {
        ViewBag.Email = email;
        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(password))
        {
            ViewBag.Error = "Email and password are required.";
            return View();
        }

        if (!IsValidEmail(email))
        {
            ViewBag.Error = "Enter a valid email address.";
            return View();
        }

        // Guessing one account from many addresses: after SignInThrottle.MaxFailures wrong passwords the account
        // waits, whatever the address. Addresses on the firewall allowlist (the operator's own) are never made to wait.
        var throttle = HttpContext.RequestServices.GetRequiredService<SignInThrottle>();
        var exempt = await _firewall.IsAllowlistedAsync(HttpContext);
        if (!exempt && throttle.LockedFor(email, DateTime.UtcNow) is { } wait)
        {
            await _audit.LogAsync(AuditActions.AuthLoginFailed, "Auth", null, email, newValues: "Refused: too many wrong passwords");
            ViewBag.Error = $"Too many wrong passwords for this account. Try again in {SignInThrottle.MinutesToWait(wait)} minutes, or use \"Forgot your password?\" below.";
            return View();
        }

        var user = await _users.GetByEmailAsync(email);
        if (!PasswordHasher.VerifyOrSpendEqualTime(password, user is null ? null : user.PasswordHash ?? ""))
        {
            if (!exempt) throttle.RecordFailure(email, DateTime.UtcNow);
            await _audit.LogAsync(AuditActions.AuthLoginFailed, "Auth", null, email);
            // A rejected sign-in returns 200, so the firewall cannot see it from the status code —
            // report it explicitly so credential-stuffing runs block themselves.
            await _firewall.RegisterFailedLoginAsync(HttpContext);
            ViewBag.Error = "That email and password don't match.";
            return View();
        }

        if (!user.IsActive)
        {
            await _audit.LogAsync(AuditActions.AuthLoginFailed, "Auth", user.Id.ToString(), email);
            await _firewall.RegisterFailedLoginAsync(HttpContext);
            ViewBag.Error = "This account is disabled. Ask an administrator to re-enable it.";
            return View();
        }

        // A hash written in the older format is replaced now, while the plain password is in hand.
        await _auth.UpgradeHashAsync(user, password);

        // Second factor (ADR-0021): a user who has turned it on proves it before any sign-in cookie exists.
        // Until then they hold only a five-minute ticket, so a stolen password alone reaches nothing.
        var twoFactor = HttpContext.RequestServices.GetRequiredService<TwoFactorService>();
        if ((await _users.GetTwoFactorAsync(user.Id))?.IsEnabled == true)
        {
            Response.Cookies.Append(TwoFactorService.TicketCookie, twoFactor.IssueTicket(user.Id, Url.IsLocalUrl(returnUrl) ? returnUrl : null),
                new CookieOptions { HttpOnly = true, Secure = Request.IsHttps, SameSite = SameSiteMode.Lax, Path = "/account/two-factor", MaxAge = TwoFactorService.TicketLifetime });
            return Redirect("/account/two-factor");
        }

        // Only now is the sign-in complete. With a second factor the count is cleared when the code is right
        // (TwoFactorController), so a stolen password cannot be used to wipe it and guess codes for ever.
        throttle.Clear(email);
        await SignInUser(user);
        await _audit.LogAsync(AuditActions.AuthLoggedIn, "Auth",
            user.Id.ToString(), user.DisplayName ?? user.Email,
            userIdOverride: user.Id, userNameOverride: user.DisplayName ?? user.Email);

        if (!string.IsNullOrEmpty(returnUrl) && Url.IsLocalUrl(returnUrl))
            return Redirect(returnUrl);

        return RedirectToAction("Index", "Dashboard");
    }

    // ── Register (First Run) ──────────────────────────────────────────────────

    /// <summary>
    /// Registration creates the site's first account (the admin). Once a site has users it is closed: it used to stay
    /// open and give every newcomer the Author role, which can publish, so anyone could sign up and post on a live
    /// site. New people join by invitation (Users → Invite). Cloud mode, where each registration is its own site, is
    /// unchanged.
    /// </summary>
    private async Task<bool> RegistrationOpenAsync() => _tenant.IsCloudMode || !await _users.AnyUsersExistAsync();

    [HttpGet("register")]
    public async Task<IActionResult> Register()
    {
        if (User.Identity?.IsAuthenticated == true)
            return RedirectToAction("Index", "Dashboard");
        if (!await RegistrationOpenAsync()) return NotFound();

        return View();
    }

    [HttpPost("register")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Register(string email, string password, string confirmPassword, string name)
    {
        ViewBag.Email = email;
        ViewBag.Name = name;
        if (User.Identity?.IsAuthenticated == true)
            return RedirectToAction("Index", "Dashboard");
        if (!await RegistrationOpenAsync()) return NotFound();

        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(password) || string.IsNullOrWhiteSpace(name))
        {
            ViewBag.Error = "All fields are required.";
            return View();
        }

        if (!IsValidEmail(email))
        {
            ViewBag.Error = "Enter a valid email address.";
            return View();
        }

        if (password != confirmPassword)
        {
            ViewBag.Error = "Passwords do not match.";
            return View();
        }

        if (!IsStrongPassword(password))
        {
            ViewBag.Error = "Password must be at least 8 characters long and contain at least one uppercase letter, one lowercase letter, and one number.";
            return View();
        }

        bool isFirstUser = !await _users.AnyUsersExistAsync();

        // ── Proactive duplicate check ────────────────────────────────────────
        var existing = await _users.GetByEmailAsync(email);
        if (existing != null)
        {
            ViewBag.Error = "An account with that email address already exists. Try logging in instead.";
            return View();
        }
        // ────────────────────────────────────────────────────────────────────

        var newUser = new User
        {
            Email = email,
            Username = email.Split('@')[0], // Simple default
            DisplayName = name,
            Role = isFirstUser ? "Admin" : "Member",
            PasswordHash = PasswordHasher.Hash(password),
            IsActive = true,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        try
        {
            var id = await _users.CreateAsync(newUser);
            newUser.Id = id;

            // Auto-seed RBAC roles & permissions if they don't exist yet
            var allRoles = await _roles.GetAllRolesAsync();
            if (allRoles.Count == 0)
            {
                // Seed roles and permissions on first registration
                using var scope = HttpContext.RequestServices.CreateScope();
                var seeder = scope.ServiceProvider.GetRequiredService<Blog.Infrastructure.Data.ApplicationDbSeeder>();
                await seeder.SeedRolesAndPermissionsAsync();
            }

            // Assign RBAC role in RolesUsers table
            var roleName = isFirstUser ? "Admin" : "Author";
            var dbRole = await _roles.GetByNameAsync(roleName);
            if (dbRole != null)
            {
                await _roles.AssignRoleToUserAsync(id, dbRole.Id);
            }
        }
        catch (Microsoft.Data.SqlClient.SqlException ex)
            when (ex.Number == 2601 || ex.Number == 2627) // unique index / primary key violation
        {
            // Determine which field caused the conflict for a targeted message
            var msg = ex.Message.Contains("username", StringComparison.OrdinalIgnoreCase)
                ? "That username is already taken. Please choose a different one."
                : "An account with that email address already exists. Try logging in instead.";

            ViewBag.Error = msg;
            return View();
        }
        catch (Exception)
        {
            ViewBag.Error = "Something went wrong while creating your account. Please try again.";
            return View();
        }

        await SignInUser(newUser);

        TempData["Success"] = "Welcome to Inkwell.";
        return RedirectToAction("Index", "Dashboard");
    }

    // ── Logout ────────────────────────────────────────────────────────────────

    [HttpPost("logout")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Logout()
    {
        await _audit.LogAsync(AuditActions.AuthLoggedOut, "Auth");
        // End this sign-in on the server too, so a copy of the cookie stops working (DeskSessionRules). If the record
        // cannot be written the person is still signed out here; the copy then lasts until its normal expiry.
        if (DeskSessionRules.SessionId(User.FindFirstValue(DeskSessionRules.SessionIdClaim)) is { } sessionId
            && Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var signedOutUserId))
        {
            try
            {
                await HttpContext.RequestServices.GetRequiredService<IEndedSessionRepository>().EndAsync(sessionId, signedOutUserId, DateTime.UtcNow);
                DeskSessionValidator.MarkEnded(HttpContext.RequestServices.GetRequiredService<IMemoryCache>(), sessionId);
            }
            catch (Exception ex)
            {
                HttpContext.RequestServices.GetRequiredService<ILogger<AccountController>>().LogWarning(ex, "Could not record the ended session {SessionId}", sessionId);
            }
        }
        await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        return RedirectToAction("Login");
    }

    // ── Self-service password reset ───────────────────────────────────────────
    //
    // The flow never reveals whether an address has an account: known and unknown addresses get
    // the same page. Only the SHA-256 hash of a token is stored; the raw token lives in the email
    // link for 30 minutes and is single-use. Requests per account are capped, and a page that
    // cannot send mail says so instead of pretending.

    [HttpGet("forgot-password")]
    public IActionResult ForgotPassword()
    {
        if (User.Identity?.IsAuthenticated == true)
            return RedirectToAction("Index", "Dashboard");
        if (!_email.IsConfigured || Blog.Web.Services.SiteOrigin.For(HttpContext) is null)
            ViewBag.EmailUnavailable = true;
        return View();
    }

    [HttpPost("forgot-password")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ForgotPassword(string email)
    {
        // The link is built on an address the site has been told is its own, never on the Host header of
        // this request, which the sender chooses: a forged one would mail a real token on someone else's
        // domain. With no such address there is no safe link to send, and the page says reset is unavailable.
        var linkBase = Blog.Web.Services.SiteOrigin.For(HttpContext);
        if (!_email.IsConfigured || linkBase is null)
        {
            ViewBag.EmailUnavailable = true;
            return View();
        }

        email = (email ?? string.Empty).Trim();
        if (email.Length > 0)
        {
            try
            {
                var user = await _users.GetByEmailAsync(email);
                if (user != null && user.IsActive)
                {
                    var recent = await _resets.CountRecentForUserAsync(user.Id, Blog.Core.Services.PasswordResetTokens.RequestWindow);
                    if (Blog.Core.Services.PasswordResetTokens.CanRequest(recent))
                    {
                        // A new link supersedes any outstanding one.
                        await _resets.InvalidateForUserAsync(user.Id);

                        var raw = Blog.Core.Services.PasswordResetTokens.Generate();
                        await _resets.CreateAsync(new PasswordResetToken
                        {
                            UserId = user.Id,
                            TokenHash = Blog.Core.Services.PasswordResetTokens.Hash(raw),
                            ExpiresAt = DateTime.UtcNow + Blog.Core.Services.PasswordResetTokens.Lifetime,
                            RequestIp = _firewall.ResolveClientIp(HttpContext)
                        });

                        var link = $"{linkBase}/account/reset-password?token={Uri.EscapeDataString(raw)}";
                        var siteName = (await _settings.GetSettingsAsync(await ResolveSettingsOwnerAsync())).SiteName;
                        if (string.IsNullOrWhiteSpace(siteName))
                            siteName = Uri.TryCreate(linkBase, UriKind.Absolute, out var origin) ? origin.Host : "this site";
                        Func<string?, string?> enc = s => System.Net.WebUtility.HtmlEncode(s);
                        // The link goes to the address stored on the account, never to the one typed into the
                        // form. The lookup compares under the database collation, which treats some different
                        // strings as equal ("straße" and "strasse", full-width and plain letters), so a typed
                        // look-alike can find a real account; mailing the typed text would hand that account's
                        // link to whoever owns the look-alike mailbox.
                        var to = user.Email;
                        var body =
                            $"<p>Someone asked to reset the password for <b>{enc(to)}</b> on {enc(siteName)}.</p>" +
                            $"<p><a href=\"{enc(link)}\">Choose a new password</a></p>" +
                            $"<p style='color:#666;font-size:12px'>The link works once and expires in {Blog.Core.Services.PasswordResetTokens.Lifetime.TotalMinutes:0} minutes. " +
                            "If you did not ask for this, ignore this email — your password has not changed.</p>";
                        await _email.SendAsync(to, user.DisplayName ?? to, $"Reset your {siteName} password", body);

                        // Audited only for a real account — logging unknown addresses would leak them into the trail.
                        await _audit.LogAsync(AuditActions.AuthPasswordResetRequested, "Auth", user.Id.ToString(), to);
                    }
                    else
                    {
                        _log.LogInformation("Password reset for {Email} suppressed: request cap reached.", email);
                    }
                }
            }
            catch (Exception ex)
            {
                // The reader still sees the neutral page; the operator sees the log.
                _log.LogWarning(ex, "Password reset request failed for {Email}.", email);
            }
        }

        ViewBag.Sent = true;
        return View();
    }

    [HttpGet("reset-password")]
    public async Task<IActionResult> ResetPassword(string? token)
    {
        if (User.Identity?.IsAuthenticated == true)
            return RedirectToAction("Index", "Dashboard");

        var row = string.IsNullOrWhiteSpace(token) ? null
            : await _resets.GetByHashAsync(Blog.Core.Services.PasswordResetTokens.Hash(token));
        if (row == null || !Blog.Core.Services.PasswordResetTokens.IsUsable(row.UsedAt, row.ExpiresAt, DateTime.UtcNow))
        {
            ViewBag.Invalid = true;
            return View();
        }

        ViewBag.Token = token;
        return View();
    }

    [HttpPost("reset-password")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ResetPassword(string? token, string? password, string? confirmPassword)
    {
        var row = string.IsNullOrWhiteSpace(token) ? null
            : await _resets.GetByHashAsync(Blog.Core.Services.PasswordResetTokens.Hash(token));
        if (row == null || !Blog.Core.Services.PasswordResetTokens.IsUsable(row.UsedAt, row.ExpiresAt, DateTime.UtcNow))
        {
            ViewBag.Invalid = true;
            return View();
        }

        var error = Blog.Core.Services.PasswordResetTokens.ValidateNewPassword(password, confirmPassword);
        if (error != null)
        {
            ViewBag.Error = error;
            ViewBag.Token = token;
            return View();
        }

        var user = await _users.GetByIdAsync(row.UserId);
        if (user == null || !user.IsActive)
        {
            ViewBag.Invalid = true;
            return View();
        }

        user.PasswordHash = _auth.HashPassword(password!);
        user.UpdatedAt = DateTime.UtcNow;
        await _users.UpdateAsync(user);
        // A reset ends every sign-in made with the old password and lifts any wait on the account.
        await _users.SetSessionsValidFromAsync(user.Id, DeskSessionValidator.CutOffNow());
        DeskSessionValidator.Forget(HttpContext.RequestServices.GetRequiredService<Microsoft.Extensions.Caching.Memory.IMemoryCache>(), user.Id);
        HttpContext.RequestServices.GetRequiredService<SignInThrottle>().Clear(user.Email);
        // Whoever knew the old password could have made an API key; a reset must not leave one behind.
        var keysRevoked = await HttpContext.RequestServices.GetRequiredService<Blog.Core.Interfaces.IApiKeyRepository>().RevokeAllForUserAsync(user.Id, DateTime.UtcNow);
        await _resets.MarkUsedAsync(row.Id);
        await _resets.InvalidateForUserAsync(user.Id);
        await _audit.LogAsync(AuditActions.AuthPasswordReset, "Auth", user.Id.ToString(), user.Email);

        TempData["Success"] = keysRevoked > 0
            ? $"Your password has been changed and your {keysRevoked} API key{(keysRevoked == 1 ? " was" : "s were")} revoked. Sign in with the new password and create new keys under Profile, API keys."
            : "Your password has been changed. Sign in with the new one.";
        return RedirectToAction("Login");
    }

    // ── Access Denied ────────────────────────────────────────────────────────

    [HttpGet("accessdenied")]
    public IActionResult AccessDenied()
    {
        TempData["Error"] = "Access Denied: You do not have permission to view that page.";
        return RedirectToAction("Index", "Dashboard");
    }

    // ── Profile ───────────────────────────────────────────────────────────────

    [HttpGet("profile")]
    [Microsoft.AspNetCore.Authorization.Authorize]
    public async Task<IActionResult> Profile()
    {
        var idString = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (idString == null || !Guid.TryParse(idString, out var id)) return RedirectToAction("Login");

        var user = await _users.GetByIdAsync(id);
        if (user == null) return RedirectToAction("Login");

        return View(user);
    }

    [HttpPost("profile")]
    [Microsoft.AspNetCore.Authorization.Authorize]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Profile(string displayName, string email, string? bio, string? avatarUrl, IFormFile? avatarFile, bool removeAvatar, string? website, string? newPassword, string? credentials, string? specialty, string? licenseNumber, string? slug, string? currentPassword = null)
    {
        var idString = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (idString == null || !Guid.TryParse(idString, out var id)) return RedirectToAction("Login");

        var user = await _users.GetByIdAsync(id);
        if (user == null) return RedirectToAction("Login");

        if (string.IsNullOrWhiteSpace(displayName) || string.IsNullOrWhiteSpace(email))
        {
            ViewBag.Error = "Name and Email are required.";
            return View(user);
        }

        if (!IsValidEmail(email))
        {
            ViewBag.Error = "Enter a valid email address.";
            return View(user);
        }

        if (!Blog.Core.Services.SafeUrl.IsEmptyOrHttp(website))
        {
            ViewBag.Error = "Website: " + Blog.Core.Services.SafeUrl.Problem;
            return View(user);
        }
        website = Blog.Core.Services.SafeUrl.HttpOrNull(website);

        // The two things that hand an account to someone else, a new sign-in address and a new password, need
        // the current password. Being signed in is not enough: a borrowed browser, or a script running in this
        // session, could otherwise change both and keep the account for good.
        email = email.Trim();
        var previousEmail = user.Email;
        var emailChanges = !string.Equals(email, user.Email, StringComparison.OrdinalIgnoreCase);
        var passwordChanges = !string.IsNullOrWhiteSpace(newPassword);
        if ((emailChanges || passwordChanges) && (string.IsNullOrEmpty(currentPassword) || !PasswordHasher.Verify(currentPassword, user.PasswordHash)))
        {
            if (!string.IsNullOrEmpty(currentPassword)) await _firewall.RegisterFailedLoginAsync(HttpContext);
            ViewBag.Error = string.IsNullOrEmpty(currentPassword)
                ? "Enter your current password to change your email address or password."
                : "That is not your current password. Nothing was changed.";
            return View(user);
        }

        user.DisplayName = displayName;
        user.Email = email;
        user.Bio = bio;
        user.Website = website;
        user.Credentials = credentials;
        user.Specialty = specialty;
        user.LicenseNumber = licenseNumber;
        user.UpdatedAt = DateTime.UtcNow;

        // Author-page slug (/author/{slug}) — use the provided value, else keep existing, else derive
        // from the display name. Always normalized and made unique across users.
        var slugSource = !string.IsNullOrWhiteSpace(slug) ? slug
            : !string.IsNullOrWhiteSpace(user.Slug) ? user.Slug
            : displayName;
        user.Slug = await _users.GenerateUniqueSlugAsync(slugSource, user.Id);

        if (removeAvatar)
        {
            RemoveOldAvatarFile(user.AvatarUrl);
            user.AvatarUrl = null;
        }
        else if (avatarFile != null && avatarFile.Length > 0)
        {
            // Every signed-in account reaches this action, so the file is trusted for nothing: it must
            // decode as a picture, and what is stored is a re-encoded WebP under a name we choose. The
            // uploaded name and bytes never reach the web root (they used to, whatever the file type).
            if (avatarFile.Length > MaxAvatarBytes)
            {
                ViewBag.Error = "The photo is larger than 2 MB. Choose a smaller picture.";
                return View(user);
            }

            var uploadsFolder = Path.Combine(Directory.GetCurrentDirectory(), "wwwroot", "uploads", "avatars");
            Directory.CreateDirectory(uploadsFolder);
            var uniqueFileName = Guid.NewGuid().ToString("N") + ".webp";
            try
            {
                // Decoding refuses a picture over the 40-megapixel limit from its header, so a small file that
                // declares a huge picture cannot exhaust memory here (this path had no size check before).
                await using var input = avatarFile.OpenReadStream();
                using var image = await Blog.Web.Services.Imaging.ImageEngine.DecodeAsync(input);
                Blog.Web.Services.Imaging.ImageEngine.ResizeToFit(image, 512, 512);
                await Blog.Web.Services.Imaging.ImageEngine.SaveAsync(image, Path.Combine(uploadsFolder, uniqueFileName), Blog.Web.Services.Imaging.PictureFormat.Webp, 85);
            }
            catch (Blog.Web.Services.ImageTooLargeException)
            {
                ViewBag.Error = "That photo is too large to process. Use a picture under 40 megapixels.";
                return View(user);
            }
            catch (Blog.Web.Services.Imaging.PictureDecodeException)
            {
                ViewBag.Error = "That file is not a picture Inkwell can read. Upload a JPEG, PNG, GIF or WebP image.";
                return View(user);
            }

            RemoveOldAvatarFile(user.AvatarUrl);
            user.AvatarUrl = "/uploads/avatars/" + uniqueFileName;
        }
        else if (avatarUrl != null)
        {
            // A typed address is shown in an <img>; accept only a web address or one of our own uploads.
            if (avatarUrl.Length > 0 && !IsSafeAvatarUrl(avatarUrl))
            {
                ViewBag.Error = "The photo address must start with https:// or be a file from the media library.";
                return View(user);
            }
            if (!string.Equals(avatarUrl, user.AvatarUrl, StringComparison.Ordinal)) RemoveOldAvatarFile(user.AvatarUrl);   // unchanged address: keep its file
            user.AvatarUrl = avatarUrl;
        }

        if (!string.IsNullOrWhiteSpace(newPassword))
        {
            if (!IsStrongPassword(newPassword))
            {
                ViewBag.Error = "New password must be at least 8 characters long and contain at least one uppercase letter, one lowercase letter, and one number.";
                return View(user);
            }
            user.PasswordHash = PasswordHasher.Hash(newPassword);
        }

        await _users.UpdateAsync(user);

        // A new password ends every other sign-in made with the old one; this session is renewed just below.
        // It also revokes the account's API keys, as a password reset does: whoever knew the old password could
        // have made one, and a key outlives the password it was created under.
        var keysRevoked = 0;
        if (passwordChanges)
        {
            await EndOtherSessionsAsync(user.Id);
            keysRevoked = await HttpContext.RequestServices.GetRequiredService<Blog.Core.Interfaces.IApiKeyRepository>().RevokeAllForUserAsync(user.Id, DateTime.UtcNow);
            await _audit.LogAsync(AuditActions.AuthPasswordChanged, "Auth", user.Id.ToString(), user.Email,
                newValues: keysRevoked > 0 ? $"{keysRevoked} API key(s) revoked" : null);
        }
        await _audit.LogAsync(AuditActions.UserProfileUpdated, "User", user.Id.ToString(), user.DisplayName ?? user.Email,
            oldValues: emailChanges ? System.Text.Json.JsonSerializer.Serialize(new { email = previousEmail }) : null,
            newValues: emailChanges ? System.Text.Json.JsonSerializer.Serialize(new { email = user.Email }) : null);

        // Refresh cookie claims if name/email changed
        await SignInUser(user);

        TempData["Success"] = !passwordChanges ? "Profile saved."
            : keysRevoked > 0 ? $"Profile saved and password changed. You are signed out everywhere else and your {keysRevoked} API key{(keysRevoked == 1 ? " was" : "s were")} revoked."
            : "Profile saved and password changed. You are signed out everywhere else.";
        return RedirectToAction("Profile");
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    /// <summary>Signs this account out on every other device and ends its API sign-in tokens; this browser stays signed in.</summary>
    [HttpPost("sign-out-everywhere")]
    [Microsoft.AspNetCore.Authorization.Authorize]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SignOutEverywhere()
    {
        var idString = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (idString == null || !Guid.TryParse(idString, out var id)) return RedirectToAction("Login");
        var user = await _users.GetByIdAsync(id);
        if (user == null) return RedirectToAction("Login");

        await EndOtherSessionsAsync(id);
        await SignInUser(user);
        await _audit.LogAsync(AuditActions.AuthSessionsEnded, "Auth", id.ToString(), user.Email);
        TempData["Success"] = "Signed out everywhere else. This browser is still signed in. API keys are not affected; revoke those under API keys.";
        return Redirect("/account/security");
    }

    private async Task EndOtherSessionsAsync(Guid userId)
    {
        await _users.SetSessionsValidFromAsync(userId, DeskSessionValidator.CutOffNow());
        DeskSessionValidator.Forget(HttpContext.RequestServices.GetRequiredService<Microsoft.Extensions.Caching.Memory.IMemoryCache>(), userId);
    }

    private const long MaxAvatarBytes = 2 * 1024 * 1024;

    /// <summary>A web address, a generated avatar, or a file under our own uploads; never a path that climbs out.</summary>
    public static bool IsSafeAvatarUrl(string url) =>
        !url.Contains("..") && !url.Contains('\\') &&!url.Any(char.IsControl)
        && (url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || url.StartsWith("/uploads/", StringComparison.Ordinal) || url.StartsWith("/avatar/", StringComparison.Ordinal));

    private void RemoveOldAvatarFile(string? currentAvatarUrl)
    {
        if (string.IsNullOrEmpty(currentAvatarUrl) || !currentAvatarUrl.StartsWith("/uploads/avatars/"))
            return;

        // Only a bare file name inside the avatars folder: the stored address was once free text, and
        // "../" in it would have deleted a file anywhere under the application.
        var fileName = Path.GetFileName(currentAvatarUrl.Substring("/uploads/avatars/".Length));
        if (string.IsNullOrEmpty(fileName) || currentAvatarUrl.Contains("..")) return;
        var filePath = Path.Combine(Directory.GetCurrentDirectory(), "wwwroot", "uploads", "avatars", fileName);

        if (System.IO.File.Exists(filePath))
        {
            System.IO.File.Delete(filePath);
        }
    }

    private Task SignInUser(User user) =>
        HttpContext.RequestServices.GetRequiredService<UserSignInService>().SignInAsync(HttpContext, user);

    private static bool IsValidEmail(string email)
    {
        if (string.IsNullOrWhiteSpace(email)) return false;
        try
        {
            return System.Text.RegularExpressions.Regex.IsMatch(email, @"^[^@\s]+@[^@\s]+\.[a-zA-Z]{2,}$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        }
        catch { return false; }
    }

    private static bool IsStrongPassword(string password)
    {
        if (string.IsNullOrWhiteSpace(password) || password.Length < 8) return false;
        
        bool hasUpper = false, hasLower = false, hasDigit = false;
        foreach (char c in password)
        {
            if (char.IsUpper(c)) hasUpper = true;
            else if (char.IsLower(c)) hasLower = true;
            else if (char.IsDigit(c)) hasDigit = true;
        }
        
        return hasUpper && hasLower && hasDigit;
    }
}

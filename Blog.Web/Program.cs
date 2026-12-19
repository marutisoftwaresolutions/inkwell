using Blog.Core.Interfaces;
using Blog.Core.Services;
using Blog.Infrastructure;
using Blog.Infrastructure.Data;
using Blog.Web.Middleware;
using Blog.Web.Services;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.FileProviders;
using Microsoft.IdentityModel.Tokens;
using System.Text;

var builder = WebApplication.CreateBuilder(args);

// Configure Kestrel limits globally to prevent server crashes on large uploads
builder.WebHost.ConfigureKestrel(serverOptions =>
{
    serverOptions.Limits.MaxRequestBodySize = 104 * 1024 * 1024; // 104 MB limit
});

// Reverse-proxy trust (Docker/Caddy) — see the app.UseForwardedHeaders() call in the pipeline below
// for the full rationale. Must be configured before builder.Build(); OFF unless explicitly enabled.
var trustForwardedHeaders = builder.Configuration.GetValue<bool>("ReverseProxy:TrustForwardedHeaders");
if (trustForwardedHeaders)
{
    builder.Services.Configure<ForwardedHeadersOptions>(options =>
    {
        options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
        options.KnownNetworks.Clear();
        options.KnownProxies.Clear();
    });
}

// ── Infrastructure (DB repositories for posts, media, etc.) ──────────────────
// The data layer is SQL Server only (DapperContext → SqlConnection). If no connection string is
// configured, fall back to SQL Server LocalDB so `dotnet run` works out of the box on a dev machine.
var connStr = builder.Configuration.GetConnectionString("DefaultConnection")
    ?? "Server=(localdb)\\MSSQLLocalDB;Database=inkwell;Trusted_Connection=True;TrustServerCertificate=True;";
builder.Services.AddInfrastructure(connStr);

// ── Core Services ─────────────────────────────────────────────────────────────
builder.Services.AddScoped<PostService>();
builder.Services.AddScoped<AuditService>();
builder.Services.AddScoped<Blog.Web.Services.SiteScope>();   // one site (self-hosted) or one site per account (cloud): taxonomy owner and listing scope
builder.Services.AddScoped<Blog.Web.Services.StarterSiteService>();   // setup wizard: starter sites
builder.Services.AddSingleton<Blog.Web.Services.DnsTxtLookup>();   // sender check (SPF, DKIM, DMARC), admin-started only
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<Blog.Core.Interfaces.IEmailService, SmtpEmailService>();
builder.Services.AddHttpClient<ReCaptchaService>();
// Comment spam gate: signed form-timing tokens (Data Protection is registered by the web host).
builder.Services.AddSingleton<Blog.Web.Services.CommentFormTokenService>();

// ── Data Protection key ring ─────────────────────────────────────────────────
// Everything protected with IDataProtector (comment-form tokens, and any secret a tenant stores)
// is only readable while the key that protected it still exists. The framework default keeps keys
// somewhere host-specific and, on IIS, sometimes nowhere durable — so a redeploy or app-pool
// change silently invalidates every stored secret. Persist them to a folder that survives
// deploys: DataProtection:KeysPath in appsettings, else App_Data/keys under the content root
// (outside wwwroot; a file-copy deploy never prunes it).
var keysPath = builder.Configuration["DataProtection:KeysPath"];
if (string.IsNullOrWhiteSpace(keysPath))
    keysPath = Path.Combine(builder.Environment.ContentRootPath, "App_Data", "keys");
builder.Services.AddSingleton<Blog.Web.Services.StartupWarnings>();
try
{
    Directory.CreateDirectory(keysPath);
    // A folder that exists but cannot be written (read-only ACL after a deploy) passes CreateDirectory
    // and then fails on the first Protect(), turning every post page and the sign-in form into a 500.
    // Prove writability now and fall back with a dashboard warning instead.
    var probe = Path.Combine(keysPath, ".write-probe");
    File.WriteAllText(probe, DateTime.UtcNow.ToString("O"));
    File.Delete(probe);
    builder.Services.AddDataProtection()
        .SetApplicationName("Inkwell")
        .PersistKeysToFileSystem(new DirectoryInfo(keysPath));
}
catch (Exception)
{
    // Fall back to the framework default rather than refuse to start; the dashboard warns.
    builder.Services.AddDataProtection().SetApplicationName("Inkwell");
    keysPath = null;
}

// ── Scheduled jobs ───────────────────────────────────────────────────────────
// One in-process scheduler; jobs are scoped so they can take repositories like a controller.
builder.Services.AddSingleton<Blog.Web.Services.Jobs.JobScheduler>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<Blog.Web.Services.Jobs.JobScheduler>());
builder.Services.AddScoped<Blog.Core.Interfaces.IScheduledJob, Blog.Web.Services.Jobs.CrawlerVisitRetentionJob>();
builder.Services.AddScoped<Blog.Core.Interfaces.IScheduledJob, Blog.Web.Services.Jobs.ErrorLogRetentionJob>();        // Error Monitor rows not seen for 90 days
// 4xx errors are counted in memory and written in batches (the same exception as TrafficRecorder: bounded, single-flight, fail-open).
builder.Services.AddSingleton<Blog.Web.Services.ErrorLogRecorder>();
// Searches per address (SearchRateLimit): the framework's own fixed-window limiter, partitioned by the address the
// firewall resolves. Every other request gets no limiter at all.
builder.Services.AddRateLimiter(options =>
{
    options.GlobalLimiter = System.Threading.RateLimiting.PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
    {
        var req = ctx.Request;
        if (!Blog.Core.Services.SearchRateLimit.IsSearch(req.Method, req.Path.Value, req.Query["q"], req.Query["search"]))
            return System.Threading.RateLimiting.RateLimitPartition.GetNoLimiter("not-a-search");
        var address = ctx.RequestServices.GetRequiredService<Blog.Web.Services.Security.IpFirewallService>().ResolveClientIp(ctx);
        if (!Blog.Core.Services.SearchRateLimit.AppliesTo(address))
            return System.Threading.RateLimiting.RateLimitPartition.GetNoLimiter("own-network");
        return System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter("search:" + address, _ => new System.Threading.RateLimiting.FixedWindowRateLimiterOptions
        {
            PermitLimit = Blog.Core.Services.SearchRateLimit.PerMinute,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0,
        });
    });
    options.OnRejected = async (context, token) =>
    {
        var response = context.HttpContext.Response;
        response.StatusCode = StatusCodes.Status429TooManyRequests;
        response.Headers.RetryAfter = "60";
        response.Headers.CacheControl = "no-store";
        response.ContentType = "text/plain; charset=utf-8";
        await response.WriteAsync(Blog.Core.Services.SearchRateLimit.Refusal, token);
    };
});
builder.Services.AddScoped<Blog.Core.Interfaces.IScheduledJob, Blog.Web.Services.Jobs.CrawlerVisitRollupJob>();      // daily crawler summary for AI Crawlers (ADR-0037)
builder.Services.AddScoped<Blog.Core.Interfaces.IScheduledJob, Blog.Web.Services.Jobs.PageViewRollupJob>();          // daily page-view summary for Analytics (ADR-0037)
builder.Services.AddScoped<Blog.Core.Interfaces.IScheduledJob, Blog.Web.Services.Jobs.PageViewRetentionJob>();       // PageViewRetentionDays; off by default
builder.Services.AddScoped<Blog.Core.Interfaces.IScheduledJob, Blog.Web.Services.Jobs.PasswordResetTokenPruneJob>();
builder.Services.AddScoped<Blog.Core.Interfaces.IScheduledJob, Blog.Web.Services.Jobs.EndedSessionPruneJob>();
builder.Services.AddScoped<Blog.Core.Interfaces.IScheduledJob, Blog.Web.Services.Jobs.OgCachePruneJob>();
builder.Services.AddScoped<Blog.Core.Interfaces.IScheduledJob, Blog.Web.Services.Jobs.WelcomeSequenceJob>();         // welcome emails after a reader confirms
builder.Services.AddScoped<Blog.Core.Interfaces.IScheduledJob, Blog.Web.Services.Jobs.WebhookDeliveryJob>();
builder.Services.AddScoped<Blog.Core.Interfaces.IScheduledJob, Blog.Web.Services.Jobs.IndexNowScheduledJob>();     // scheduled posts to IndexNow when they go live (needs CanonicalHost)
builder.Services.AddScoped<Blog.Web.Services.Jobs.WebhookDeliveryJob>();
// Webhooks: publishing only queues (WebhookPublisher); the job above sends through the SSRF-guarded sender.
builder.Services.AddScoped<Blog.Web.Services.Webhooks.WebhookPublisher>();
builder.Services.AddScoped<Blog.Web.Services.MenuService>();
builder.Services.AddScoped<Blog.Web.Services.DeskShellService>(); // admin shell model (sidebar, topbar, command palette), once per request
builder.Services.AddSingleton<Blog.Web.Services.Webhooks.IWebhookSender, Blog.Web.Services.Webhooks.WebhookSender>();
// Bookmark block: fetches a linked page for its title and description, through the same public-addresses-only guard.
builder.Services.AddSingleton<Blog.Web.Services.ILinkPreviewFetcher, Blog.Web.Services.LinkPreviewFetcher>();
// Backups (ADR-0019): ZIPs outside the web root (Backups:Path, default App_Data/backups), made by the job.
builder.Services.AddSingleton(sp =>
{
    var env = sp.GetRequiredService<IWebHostEnvironment>();
    var folder = builder.Configuration["Backups:Path"];
    if (string.IsNullOrWhiteSpace(folder)) folder = Path.Combine(env.ContentRootPath, "App_Data", "backups");
    var keep = builder.Configuration.GetValue<int?>("Backups:Keep") ?? 10;
    // Automatic backups: every N days (Backups:EveryDays), off when absent or 0 (BackupSchedule).
    var everyDays = Blog.Core.Services.BackupSchedule.Normalize(builder.Configuration.GetValue<int?>("Backups:EveryDays"));
    return new Blog.Web.Services.Backups.BackupPaths(folder, Path.Combine(env.WebRootPath, "uploads"), Math.Max(1, keep), everyDays);
});
builder.Services.AddScoped<Blog.Web.Services.Backups.BackupService>();
// Content export (ADR-0020): WordPress WXR / Ghost ZIP downloads, written to App_Data/exports and deleted on close.
builder.Services.AddScoped<Blog.Web.Services.Export.ExportService>();
// Direct push to WordPress / Ghost (ADR-0029): run by the job in batches; credentials held in memory only.
builder.Services.AddSingleton<Blog.Web.Services.Export.Push.IPushClientFactory, Blog.Web.Services.Export.Push.PushClientFactory>();
builder.Services.AddSingleton<Blog.Web.Services.Export.Push.PushCredentialStore>();
builder.Services.AddScoped<Blog.Web.Services.Export.Push.ExportPushService>();
builder.Services.AddScoped<Blog.Core.Interfaces.IScheduledJob, Blog.Web.Services.Jobs.ExportPushJob>();
// Contact forms (ADR-0030): rendered into pages on the server; submissions pruned nightly by their form's retention.
builder.Services.AddScoped<Blog.Web.Services.Forms.FormEmbedRenderer>();
builder.Services.AddScoped<Blog.Core.Interfaces.IScheduledJob, Blog.Web.Services.Jobs.FormSubmissionRetentionJob>();
// Responsive images (ADR-0032): narrower WebP copies of uploads, made at upload and by the job; srcset added at render.
builder.Services.AddSingleton<Blog.Web.Services.ResponsiveImageStore>();
builder.Services.AddScoped<Blog.Core.Interfaces.IScheduledJob, Blog.Web.Services.Jobs.ImageVariantJob>();
// Two-factor sign-in (ADR-0021) and the one place a sign-in cookie is issued.
builder.Services.AddScoped<Blog.Web.Services.TwoFactorService>();
builder.Services.AddScoped<Blog.Web.Services.CustomFieldsEditor>();   // custom fields in the post and page editors (ADR-0025)
builder.Services.AddScoped<Blog.Web.Services.SiteDates>();   // every human-readable date: site time zone + locale (ADR-0027)
builder.Services.AddScoped<Blog.Web.Services.DateSettingsCatalog>();   // countries, zones and date formats offered in Settings (ADR-0027)
builder.Services.AddScoped<Blog.Web.Services.UserSignInService>();
builder.Services.AddScoped<Blog.Core.Interfaces.IScheduledJob, Blog.Web.Services.Jobs.BackupJob>();

// Scheduled scripts (ADR-0039): SQL files from ScheduledScripts:Folder (default App_Data/jobs) run hourly/daily/weekly
// by the in-process scheduler; schedules pinned in ScheduledScripts:Jobs are re-asserted at startup and read-only in the Desk.
builder.Services.AddSingleton(sp =>
{
    var o = new Blog.Web.Services.Jobs.ScheduledScriptOptions();
    builder.Configuration.GetSection("ScheduledScripts").Bind(o);
    return o;
});
builder.Services.AddScoped<Blog.Web.Services.Jobs.ScheduledScriptRunner>();

// Built-in job controls (ADR-0040): Jobs:LockedJobs lists jobs the Desk may not pause or re-time.
builder.Services.AddSingleton(sp =>
{
    var o = new Blog.Web.Services.Jobs.JobControlOptions();
    builder.Configuration.GetSection("Jobs").Bind(o);
    return o;
});
builder.Services.AddScoped<Blog.Core.Interfaces.IScheduledJob, Blog.Web.Services.Jobs.ScheduledScriptJob>();
builder.Services.AddScoped<Blog.Core.Interfaces.IScheduledJob, Blog.Web.Services.Jobs.NewsletterSendJob>();   // queued newsletters, in batches (ADR-0028)
builder.Services.AddScoped<Blog.Web.Services.Newsletter.NewsletterService>();
// Called by WebhookPublisher when a post goes live; creates a newsletter draft when the site asked for one.
builder.Services.AddScoped<Blog.Web.Services.Newsletter.PublishNewsletterDrafter>();

// ── Search Console ───────────────────────────────────────────────────────────
// Per-tenant service-account credentials (Data-Protection-encrypted), a two-endpoint HTTP client,
// a nightly sync job, and the read side the editor / Content Health / dashboard consume.
builder.Services.AddSingleton<Blog.Web.Services.SearchConsole.SearchConsoleCredentialStore>();
builder.Services.AddHttpClient<Blog.Web.Services.SearchConsole.SearchConsoleClient>(c => c.Timeout = TimeSpan.FromSeconds(60));
builder.Services.AddScoped<Blog.Web.Services.SearchConsole.SearchPerformanceService>();
builder.Services.AddScoped<Blog.Core.Interfaces.IScheduledJob, Blog.Web.Services.SearchConsole.SearchConsoleSyncJob>();

// Revision history for posts and pages (written on save, pruned to Settings → RevisionsPerItem).
builder.Services.AddScoped<Blog.Web.Services.RevisionService>();
// Signed, expiring preview links for unpublished posts (nothing stored).
builder.Services.AddSingleton<Blog.Web.Services.PreviewLinkService>();
builder.Services.AddSingleton<Blog.Web.Services.PageViewBeaconService>();
builder.Services.AddHttpClient<IndexNowService>(c => c.Timeout = TimeSpan.FromSeconds(8));
builder.Services.AddScoped<ErrorLogService>();

// ── Security: automatic IP blocking ───────────────────────────────────────────
// Singleton: keeps the rule snapshot and the sliding-window threat scores in memory so the
// enforcement path costs no database work per request.
builder.Services.AddSingleton<Blog.Web.Services.Security.IpFirewallService>();

// ── Content importer (WordPress / Ghost) ──────────────────────────────────────
builder.Services.AddScoped<IImageProcessingService, ImageProcessingService>();
builder.Services.AddScoped<Blog.Web.Services.Import.HtmlRewriter>();
builder.Services.AddScoped<Blog.Web.Services.Import.IContentImporter, Blog.Web.Services.Import.WordPressImporter>();
builder.Services.AddScoped<Blog.Web.Services.Import.IContentImporter, Blog.Web.Services.Import.GhostImporter>();
builder.Services.AddHttpClient<Blog.Web.Services.Import.ImageImportService>(c =>
{
    c.Timeout = TimeSpan.FromSeconds(20);
    c.MaxResponseContentBufferSize = 20 * 1024 * 1024; // 20 MB cap per image
    c.DefaultRequestHeaders.UserAgent.ParseAdd("InkwellImporter/1.0");
})
// The image addresses come from the imported file, which is somebody else's text. The handler refuses private
// and loopback addresses at the moment of connecting and never follows a redirect, so a picture link cannot be
// used to make this server call something on its own network (checking the address before the request was not
// enough: the answer could redirect, or the name could resolve differently the second time).
.ConfigurePrimaryHttpMessageHandler(() => Blog.Web.Services.PublicNetwork.Handler());
builder.Services.AddScoped<Blog.Web.Services.Import.ImportProcessor>();

// ── Multi-Tenancy ─────────────────────────────────────────────────────────────
builder.Services.AddScoped<TenantContext>();
builder.Services.AddScoped<ITenantContext>(sp => sp.GetRequiredService<TenantContext>());

// ── Authentication: the Desk cookie (default) and API bearer tokens (ADR-0033) ──
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(CookieAuthenticationDefaults.AuthenticationScheme, options =>
    {
        options.LoginPath = "/account/login";
        options.LogoutPath = "/account/logout";
        options.AccessDeniedPath = "/account/accessdenied";
        options.ExpireTimeSpan = TimeSpan.FromHours(8);
        options.SlidingExpiration = true;
        options.Cookie.HttpOnly = true;
        options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
        options.Cookie.SameSite = SameSiteMode.Lax;
        // A cookie for a deleted or disabled account stops working within a minute (at once when an admin acts).
        options.Events.OnValidatePrincipal = DeskSessionValidator.ValidateAsync;
    })
    // Only endpoints that name this scheme (the /api controllers) read a bearer token; the Desk never does.
    .AddJwtBearer(JwtBearerDefaults.AuthenticationScheme, options => ApiTokenService.Configure(options, builder.Configuration));
builder.Services.AddSingleton<ApiTokenService>();
// Per-account wait after repeated wrong passwords (in memory; the IP firewall covers per-address guessing).
builder.Services.AddSingleton<Blog.Core.Services.SignInThrottle>();
builder.Services.AddSingleton<Blog.Core.Services.SignupLimit>();   // newsletter sign-ups per address, confirmation mails per email

builder.Services.AddAuthorization(options =>
{
    // Role-based policies
    options.AddPolicy("AdminOnly", policy => policy.RequireRole("Admin"));
    options.AddPolicy("EditorOrAbove", policy => policy.RequireRole("Admin", "Editor"));

    // Permission-based policies (claims loaded from RBAC tables at sign-in)
    options.AddPolicy("CanEditPosts", policy => policy.RequireClaim("Permission", "posts.edit"));
    options.AddPolicy("CanPublishPosts", policy => policy.RequireClaim("Permission", "posts.publish"));
    options.AddPolicy("CanDeletePosts", policy => policy.RequireClaim("Permission", "posts.delete"));
    options.AddPolicy("CanManagePages", policy => policy.RequireClaim("Permission", "pages.manage"));
    options.AddPolicy("CanManageComments", policy => policy.RequireClaim("Permission", "comments.manage"));
    // Categories, tags and series: on a self-hosted site they are one set shared by every writer, so only Admins and
    // Editors manage them (an Author still tags their own posts in the editor). Cloud mode: the permission alone.
    var sharedTaxonomyCloud = string.Equals(builder.Configuration["DeploymentMode"], "Cloud", StringComparison.OrdinalIgnoreCase);
    options.AddPolicy("CanManageCategories", policy => policy.RequireClaim("Permission", "categories.manage")
        .RequireAssertion(ctx => Blog.Core.Services.SiteScopeRules.MayManageSharedTaxonomy(sharedTaxonomyCloud, ctx.User.IsInRole("Admin") || ctx.User.IsInRole("Editor"))));
    options.AddPolicy("CanManageTags", policy => policy.RequireClaim("Permission", "tags.manage")
        .RequireAssertion(ctx => Blog.Core.Services.SiteScopeRules.MayManageSharedTaxonomy(sharedTaxonomyCloud, ctx.User.IsInRole("Admin") || ctx.User.IsInRole("Editor"))));
    options.AddPolicy("CanManageMedia", policy => policy.RequireClaim("Permission", "media.manage"));
    options.AddPolicy("CanManageSettings", policy => policy.RequireClaim("Permission", "settings.manage"));
    options.AddPolicy("CanManageThemes", policy => policy.RequireClaim("Permission", "themes.manage"));
});
builder.Services.AddControllersWithViews();
// The anti-forgery cookie follows the sign-in cookie: marked Secure whenever the request is HTTPS. The framework
// default (None) sent it without the flag even over HTTPS (E2E + VAPT pass, 2026-12-13).
builder.Services.AddAntiforgery(o => o.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest);
builder.Services.AddMemoryCache();
// Page views (recorded by the page-view beacon) and crawler visits (CrawlerVisitMiddleware) are buffered in
// memory by TrafficRecorder and written in batches.
builder.Services.AddSingleton<Blog.Web.Services.CrawlerVerifier>();
// Reader IPs are pseudonymised with a per-install secret kept beside the key ring (ADR-0015).
builder.Services.AddSingleton(sp => new Blog.Web.Services.IpHasher(keysPath,
    sp.GetRequiredService<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>(),
    sp.GetRequiredService<ILogger<Blog.Web.Services.IpHasher>>()));
// Goal counters: an in-memory tally written as daily rows at most every 30 seconds (same exception as TrafficRecorder).
builder.Services.AddSingleton<Blog.Web.Services.GoalRecorder>();
// Maintenance mode (the holding page readers get while it is on) and the email to moderators about a new comment.
builder.Services.AddSingleton<Blog.Web.Services.MaintenanceGate>();
builder.Services.AddSingleton<Blog.Web.Services.CommentNoticeThrottle>();
builder.Services.AddScoped<Blog.Web.Services.CommentNotifier>();
builder.Services.AddSingleton<Blog.Web.Services.TrafficRecorder>();
builder.Services.AddRouting(options => options.LowercaseUrls = true);

var oldUploads = Path.Combine(builder.Environment.ContentRootPath, "Uploads");
var newUploads = Path.Combine(builder.Environment.ContentRootPath, "wwwroot", "uploads");
if (Directory.Exists(oldUploads))
{
    try 
    {
        if (!Directory.Exists(newUploads)) Directory.CreateDirectory(newUploads);
        foreach (var dirPath in Directory.GetDirectories(oldUploads, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(dirPath.Replace(oldUploads, newUploads));
        foreach (var filePath in Directory.GetFiles(oldUploads, "*.*", SearchOption.AllDirectories))
        {
            var target = filePath.Replace(oldUploads, newUploads);
            if (!File.Exists(target)) File.Move(filePath, target);
        }
        
        // Safety cleanup explicitly requested by user
        Directory.Delete(oldUploads, true);
    } 
    catch { }
}

var app = builder.Build();

// Write whatever analytics are still buffered before the process exits (app-pool recycle, deploy).
// Bounded so a slow database can never hold up shutdown.
app.Lifetime.ApplicationStopping.Register(() =>
{
    try { app.Services.GetRequiredService<Blog.Web.Services.TrafficRecorder>().FlushAsync().Wait(TimeSpan.FromSeconds(5)); }
    catch { /* shutting down */ }
    try { app.Services.GetRequiredService<Blog.Web.Services.GoalRecorder>().FlushAsync().Wait(TimeSpan.FromSeconds(3)); }
    catch { /* analytics must never block shutdown */ }
    try { app.Services.GetRequiredService<Blog.Web.Services.ErrorLogRecorder>().FlushAsync().Wait(TimeSpan.FromSeconds(3)); }
    catch { /* the Error Monitor must never block shutdown */ }
});

var startupWarnings = app.Services.GetRequiredService<Blog.Web.Services.StartupWarnings>();
// The .NET runtime carries its own security fixes; say so when this server is behind the level the release was tested on.
if (Blog.Core.Services.RuntimeBaseline.Problem(Environment.Version) is { } runtimeProblem)
{
    app.Logger.LogWarning("{Problem}", runtimeProblem);
    startupWarnings.Add(runtimeProblem);
}
if (keysPath is null)
    startupWarnings.Add("Data Protection keys could not be persisted to disk, so stored secrets and comment-form tokens will not survive a restart. Set DataProtection:KeysPath in appsettings to a writable folder outside the web root.");
else
    app.Logger.LogInformation("Data Protection keys persisted at {Path}.", keysPath);
if (ApiTokenService.ConfigProblem(builder.Configuration) is { } jwtProblem)
    startupWarnings.Add(jwtProblem + " The Desk is not affected.");
// Emails that carry a link need an address the site trusts as its own (TrustedOrigin); say so when there is none.
if (Blog.Core.Services.TrustedOrigin.Problem(app.Environment.IsDevelopment(), app.Configuration["CanonicalHost"], app.Configuration["AllowedHosts"]) is { } originProblem)
{
    app.Logger.LogWarning("{Problem}", originProblem);
    startupWarnings.Add(originProblem);
}

// Deploy hygiene — shadowed routes. Static-file middleware runs BEFORE routing, so a file left in
// wwwroot at the same path as a mapped endpoint silently replaces it: the route still exists,
// still passes its tests, and is never reached. A stale llms.txt did this on a live site for
// months. The four AI/SEO files that were once static are deleted outright (they are regenerated
// per request); anything else that shadows a route is reported on Admin → Dashboard, not deleted,
// because it may be a deliberate override. Non-fatal.
try
{
    var webRoot = app.Environment.WebRootPath
        ?? Path.Combine(AppContext.BaseDirectory, "wwwroot");
    foreach (var stale in new[] { "llms.txt", "llms-full.txt", "sitemap.xml", "robots.txt" })
    {
        var path = Path.Combine(webRoot, stale);
        if (File.Exists(path))
        {
            File.Delete(path);
            app.Logger.LogInformation("Removed stale static {File} so the dynamic route serves it.", stale);
        }
    }

    var patterns = app.Services.GetRequiredService<Microsoft.AspNetCore.Routing.EndpointDataSource>().Endpoints
        .OfType<Microsoft.AspNetCore.Routing.RouteEndpoint>()
        .Select(e => e.RoutePattern.RawText);
    var shadowed = Blog.Core.Services.ShadowedRoutes.Find(patterns,
        rel => File.Exists(Path.Combine(webRoot, rel.Replace('/', Path.DirectorySeparatorChar))));
    foreach (var rel in shadowed)
    {
        app.Logger.LogWarning("wwwroot/{File} shadows a mapped route; the dynamic endpoint is never reached.", rel);
        startupWarnings.Add($"wwwroot/{rel} shadows the /{rel} route — the file is served and the application code for that path never runs. Remove the file from the server if the route is the intended behaviour.");
    }
}
catch (Exception ex)
{
    app.Logger.LogWarning(ex, "Shadowed-route check skipped (non-fatal).");
}

// Run migrations and taxonomy seeding on startup
using (var scope = app.Services.CreateScope())
{
    try {
        // First run: create the database and its schema when they are missing (README Quick Start).
        var boot = scope.ServiceProvider.GetRequiredService<Blog.Infrastructure.Data.DatabaseBootstrapper>().EnsureAsync().GetAwaiter().GetResult();
        if (boot.Problem is not null) startupWarnings.Add(boot.Problem);
    } catch (Exception ex) {
        app.Logger.LogError(ex, "First-run database setup error");
    }

    try {
        var migrator = scope.ServiceProvider.GetRequiredService<MigrationService>();
        migrator.RunAsync().Wait();
        foreach (var deferred in migrator.Deferred) startupWarnings.Add(deferred);
        // A failed upgrade step used to leave only a log line; the site then failed page by page with no clue why.
        if (migrator.Failures.Count > 0)
            startupWarnings.Add($"The database upgrade did not finish: {migrator.Failures.Count} step{(migrator.Failures.Count == 1 ? "" : "s")} failed, so features that need {(migrator.Failures.Count == 1 ? "it" : "them")} may fail. " +
                $"First: {migrator.Failures[0]}. The full errors are in the application log under \"{Blog.Infrastructure.Data.MigrationService.FailureLogPhrase}\". Fix the cause (often a permission or a full disk) and restart the site; every step is safe to run again.");
    } catch (Exception ex) {
        app.Logger.LogError(ex, Blog.Infrastructure.Data.MigrationService.FailureLogPhrase + " (startup)");
        startupWarnings.Add("The database upgrade could not run: " + (ex.Message ?? "").Split('\n')[0] + ". See the application log.");
    }

    // A self-hosted site is one site: every category, tag and series belongs to the site owner, so every writer's
    // posts reach the archives (SiteScopeRules). Idempotent; never in cloud mode, where each account is its own site.
    if (!string.Equals(app.Configuration["DeploymentMode"], "Cloud", StringComparison.OrdinalIgnoreCase))
    {
        try { scope.ServiceProvider.GetRequiredService<Blog.Infrastructure.Data.SiteTaxonomyAdoption>().RunAsync().GetAwaiter().GetResult(); }
        catch (Exception ex) { app.Logger.LogError(ex, "Shared categories, tags and series could not be assigned to the site owner (startup)"); }
    }

    try {
        // Default roles and permissions exist on every install, however the first admin was created.
        scope.ServiceProvider.GetRequiredService<Blog.Infrastructure.Data.ApplicationDbSeeder>().SeedRolesAndPermissionsAsync().GetAwaiter().GetResult();
        scope.ServiceProvider.GetRequiredService<Blog.Core.Interfaces.IRoleRepository>().AssignMissingAdminRolesAsync().GetAwaiter().GetResult();
    } catch (Exception ex) {
        app.Logger.LogError(ex, "Role seeding error");
    }

    try {
        // Scheduled scripts pinned in configuration (ADR-0039): upsert each as a read-only "config" row so the
        // scheduler runs them and no Desk user can remove them; a config entry that disappears is deleted.
        var scriptOptions = scope.ServiceProvider.GetRequiredService<Blog.Web.Services.Jobs.ScheduledScriptOptions>();
        var scriptRepo = scope.ServiceProvider.GetRequiredService<Blog.Core.Interfaces.IScheduledScriptRepository>();
        var existingConfig = scriptRepo.GetAllAsync().GetAwaiter().GetResult().Where(s => s.IsFromConfig).ToList();
        var wanted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in scriptOptions.Jobs)
        {
            if (!TimeSpan.TryParse(c.TimeUtc, out var time)) time = new TimeSpan(3, 0, 0);
            int? day = null;
            if (!string.IsNullOrWhiteSpace(c.DayOfWeek))
                day = int.TryParse(c.DayOfWeek, out var n) ? n : Enum.TryParse<DayOfWeek>(c.DayOfWeek, true, out var dw) ? (int)dw : null;
            var error = Blog.Core.Services.ScriptSchedule.Validate(c.Name, c.File, c.Frequency?.ToLowerInvariant(), day, time);
            if (error is not null) { startupWarnings.Add($"ScheduledScripts:Jobs entry \"{c.Name}\" ignored: {error}"); continue; }
            wanted.Add(c.Name.Trim());
            var row = scriptRepo.GetByNameAsync(c.Name.Trim()).GetAwaiter().GetResult() ?? new Blog.Core.Domain.ScheduledScript { Name = c.Name.Trim() };
            row.ScriptFile = c.File.Trim(); row.Frequency = c.Frequency!.ToLowerInvariant(); row.DayOfWeek = day; row.TimeOfDayUtc = time;
            row.Enabled = true; row.Source = Blog.Core.Domain.ScriptSources.Config;
            row.NextRunAt ??= Blog.Core.Services.ScriptSchedule.NextRun(row, DateTime.UtcNow);
            scriptRepo.UpsertAsync(row).GetAwaiter().GetResult();
        }
        foreach (var stale in existingConfig.Where(s => !wanted.Contains(s.Name)))
            scriptRepo.DeleteAsync(stale.Id).GetAwaiter().GetResult();
    } catch (Exception ex) {
        app.Logger.LogError(ex, "Scheduled scripts config sync error");
    }

    try {
        // Backfill author-page slugs for any pre-existing users that have none (idempotent).
        var userRepo = scope.ServiceProvider.GetRequiredService<Blog.Core.Interfaces.IUserRepository>();
        var filled = userRepo.BackfillMissingSlugsAsync().GetAwaiter().GetResult();
        if (filled > 0) app.Logger.LogInformation("User slug backfill: assigned {Count} author slug(s).", filled);
    } catch (Exception ex) {
        app.Logger.LogError(ex, "User Slug Backfill Error");
    }
}

// ── Pipeline ──────────────────────────────────────────────────────────────────

// Reverse-proxy trust (Docker/Caddy, or any deployment where Kestrel is not internet-facing) — OFF
// by default, matching the "proxy headers are untrusted by default" security invariant. A bare
// self-hosted IIS/Kestrel deployment (the existing default) talks to readers directly and must not
// enable this. Behind Caddy, Kestrel only ever sees plain http and the container's bridge-network
// address, so without this: the CanonicalHost redirect below loops forever (req.Scheme never reads
// "https"), and every reader, the IP firewall and the page-view beacon all see Caddy's address
// instead of the real client. Safe to trust any address here specifically because the compose
// deployment never publishes the app's own port to the host — only Caddy's 80/443 are reachable
// from outside, so nothing but Caddy can ever reach this middleware. (Registered as an Options
// instance up front, alongside the other builder.Services calls — see near the top of this file —
// because it must be configured before builder.Build() runs; only app.UseForwardedHeaders() itself
// belongs down here in the pipeline.)
if (trustForwardedHeaders)
{
    app.UseForwardedHeaders();
}

if (app.Environment.IsDevelopment())
{
    app.UseDeveloperExceptionPage();
}
else
{
    // Render the friendly 500 page for unhandled exceptions in production.
    app.UseExceptionHandler("/error/500");
}

// IP firewall — refuse blocked addresses before any other work happens, and score failing
// requests on the way out so scanners block themselves. Fail-open: if it cannot reach the
// database it lets traffic through rather than taking the site down.
app.UseIpFirewall();
// Defensive response headers (nosniff, referrer policy, framing, a content security policy). After the
// firewall, before everything that produces a response, so static files and error pages carry them too.
app.UseMiddleware<Blog.Web.Middleware.SecurityHeadersMiddleware>();
// Plain HTTP → HTTPS on the same host, only when Security:HttpsRedirect is on (see HttpsRedirectMiddleware for why it is
// off by default). Not added when the CanonicalHost redirect below is active: that one already sends every request to
// HTTPS on the canonical host, and running both would make a request take two hops.
if (Blog.Web.Middleware.HttpsRedirectMiddleware.Enabled(app.Configuration)
    && !Blog.Web.Middleware.HttpsRedirectMiddleware.CanonicalRedirectActive(app.Configuration["CanonicalHost"], app.Environment.IsDevelopment()))
    app.UseMiddleware<Blog.Web.Middleware.HttpsRedirectMiddleware>();

// Health endpoints for a container platform or an uptime monitor, answered here, before anything that
// needs the database, so they still answer when it is down. They say only "ok" or "unavailable": no
// version, no detail. /health/live means the process serves requests; /health/ready also needs the
// database to answer within two seconds.
app.Use(async (ctx, next) =>
{
    var path = ctx.Request.Path.Value;
    if (path is null || !path.StartsWith("/health/", StringComparison.OrdinalIgnoreCase)) { await next(); return; }
    var ready = path.Equals("/health/ready", StringComparison.OrdinalIgnoreCase);
    if (!ready && !path.Equals("/health/live", StringComparison.OrdinalIgnoreCase)) { await next(); return; }

    var ok = true;
    if (ready)
    {
        try
        {
            await using var conn = ctx.RequestServices.GetRequiredService<Blog.Infrastructure.Data.DapperContext>().CreateSqlConnection();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await conn.OpenAsync(cts.Token);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT 1";
            cmd.CommandTimeout = 2;
            await cmd.ExecuteScalarAsync(cts.Token);
        }
        catch { ok = false; }
    }
    ctx.Response.StatusCode = ok ? StatusCodes.Status200OK : StatusCodes.Status503ServiceUnavailable;
    ctx.Response.ContentType = "text/plain";
    ctx.Response.Headers.CacheControl = "no-store";
    await ctx.Response.WriteAsync(ok ? "ok" : "unavailable");
});

// Canonical host redirect: outside Development every request is sent to https on the configured host.
var canonicalHost = app.Configuration["CanonicalHost"];
if (!string.IsNullOrEmpty(canonicalHost) && !app.Environment.IsDevelopment())
{
    app.Use(async (ctx, next) =>
    {
        var req = ctx.Request;
        if (req.Scheme != "https" || !string.Equals(req.Host.Value, canonicalHost, StringComparison.OrdinalIgnoreCase))
        {
            var url = $"https://{canonicalHost}{req.PathBase}{req.Path}{req.QueryString}";
            ctx.Response.StatusCode = 301;
            ctx.Response.Headers.Location = url;
            return;
        }
        await next();
    });
}

// Lowercase-path canonicalization — 301 inbound mixed-case page URLs to their lowercase form.
// (RouteOptions.LowercaseUrls above only affects GENERATED links, not inbound requests, so an
// inbound /Best-Optometry-EHR-Software-2026 would otherwise serve a 200 duplicate.) Skips static
// assets (paths with a file extension) and non-GET/HEAD so filenames and form posts are untouched.
app.Use(async (ctx, next) =>
{
    var path = ctx.Request.Path.Value;
    if (!string.IsNullOrEmpty(path) && path.Length > 1
        && (HttpMethods.IsGet(ctx.Request.Method) || HttpMethods.IsHead(ctx.Request.Method))
        && !System.IO.Path.HasExtension(path)
        // A preview link carries a mixed-case token; lowercasing it made every preview link a 404.
        && !Blog.Core.Services.CaseSensitivePaths.Keeps(path)
        && path.Any(char.IsUpper))
    {
        var lower = path.ToLowerInvariant();
        ctx.Response.StatusCode = 301;
        ctx.Response.Headers.Location = $"{ctx.Request.PathBase}{lower}{ctx.Request.QueryString}";
        return;
    }
    await next();
});

// Error logging — record unhandled exceptions (500) grouped, then rethrow so the
// dev page / UseExceptionHandler above renders the response. Non-fatal (swallows its own errors).
app.Use(async (ctx, next) =>
{
    try { await next(); }
    catch (Exception ex)
    {
        var svc = ctx.RequestServices.GetService<Blog.Web.Services.ErrorLogService>();
        if (svc != null) await svc.RecordAsync(ctx, StatusCodes.Status500InternalServerError, ex);
        throw;
    }
});

app.UseStatusCodePagesWithReExecute("/error/{0}");

// Core wwwroot file serving. A file asked for with its version stamp (?v=, which asp-append-version adds and changes
// whenever the file does) can be kept by the browser for a year: it never has to ask again until the stamp changes.
// Without the stamp the default stays, so an unversioned file is still revalidated.
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = ctx =>
    {
        if (ctx.Context.Request.Query.ContainsKey("v"))
            ctx.Context.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
    },
});

// HEAD support for MVC routes. Runs after static files (which already handle HEAD natively) and
// before routing, which matches methods exactly and would otherwise answer every HEAD with a 405.
app.UseHeadRequests();

// Searches per address (after the firewall, before routing, like every middleware added since).
app.UseRateLimiter();
app.UseRouting();
app.UseAuthentication();
app.UseAuthorization();
// Two-factor requirement (ADR-0021): needs the signed-in user, so it sits right after authorization.
app.UseMiddleware<Blog.Web.Middleware.TwoFactorEnforcementMiddleware>();
// A brand-new self-hosted install opens the setup wizard from the home page (remembered once installed).
app.UseMiddleware<Blog.Web.Middleware.FirstRunRedirectMiddleware>();
app.UseTenantResolution();
// Maintenance mode: needs the signed-in user (staff pass) and the tenant, so it sits after both. Fails open.
app.UseMiddleware<Blog.Web.Middleware.MaintenanceModeMiddleware>();
app.UseCrawlerVisitTracking();

// ── Routes ────────────────────────────────────────────────────────────────────
// "/admin" on its own: every Desk screen lives under /admin/<area>, and people type the short form
// (and docs say "sign in at /admin"). Without this it was a 404 that also fed the firewall's 404 score.
app.MapGet("/admin", () => Results.Redirect("/admin/dashboard", permanent: true));

// security.txt (RFC 9116): where to report a problem with this site. Generated, so Expires is never
// stale; absent (404) until the operator sets Security:Contact. No database call.
app.MapGet("/.well-known/security.txt", (HttpContext ctx, IConfiguration config) =>
{
    var host = config["CanonicalHost"];
    var canonical = !string.IsNullOrWhiteSpace(host) ? $"https://{host.Trim()}/.well-known/security.txt"
        : ctx.Request.IsHttps ? $"https://{ctx.Request.Host}/.well-known/security.txt" : null;
    var text = Blog.Core.Services.SecurityTxt.Build(config["Security:Contact"], config["Security:PolicyUrl"], canonical, null, DateTime.UtcNow);
    return text is null ? Results.NotFound() : Results.Text(text, "text/plain; charset=utf-8");
});

// Attribute-routed controllers (admin, API)
app.MapControllers();

// Conventional routes
app.MapControllerRoute(
    name: "setup",
    pattern: "setup/{action=Index}/{id?}",
    defaults: new { controller = "Setup" });

app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Account}/{action=Login}/{id?}");

app.Run();

public partial class Program { }

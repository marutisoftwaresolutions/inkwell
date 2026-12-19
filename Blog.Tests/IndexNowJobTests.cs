using System.Net;
using Blog.Core.Domain;
using Blog.Core.Interfaces;
using Blog.Web.Services;
using Blog.Web.Services.Jobs;
using Dapper;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Blog.Tests;

/// <summary>
/// The real IndexNow job and service against the database, with the outbound request captured instead of sent:
/// a scheduled post that went live is submitted with its archives, and an edit that moved a post out of a
/// category submits the category it left. IndexNow is switched on only inside this test's own host (a wrapped
/// settings repository), never in the shared settings, so no other test can reach api.indexnow.org.
/// </summary>
public class IndexNowJobTests : IClassFixture<WebApplicationFactory<Program>>
{
    private const string Host = "blog.example.invalid";
    private readonly WebApplicationFactory<Program> _factory;
    public IndexNowJobTests(WebApplicationFactory<Program> factory) => _factory = factory;

    [Fact]
    public async Task Job_does_nothing_without_a_site_address()
    {
        if (!TestDatabase.Available(_factory)) return;   // no database on this machine: skip
        var handler = new RecordingHandler();
        using var app = Host_(handler, canonicalHost: "");
        using var scope = app.Services.CreateScope();
        var job = scope.ServiceProvider.GetServices<IScheduledJob>().OfType<IndexNowScheduledJob>().Single();
        Assert.StartsWith("Skipped: CanonicalHost", await job.RunAsync(CancellationToken.None));
        Assert.Empty(handler.Bodies);
    }

    [Fact]
    public async Task Submissions_use_CanonicalHost_and_ignore_a_forged_Host_header()
    {
        if (!TestDatabase.Available(_factory)) return;
        var forged = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        forged.Request.Scheme = "http";
        forged.Request.Host = new Microsoft.AspNetCore.Http.HostString("evil.example");

        using (var app = Host_(new RecordingHandler(), canonicalHost: Host))
        using (var scope = app.Services.CreateScope())
            Assert.Equal("https://" + Host, scope.ServiceProvider.GetRequiredService<IndexNowService>().SiteOrigin(forged));

        // A site that has not been told its address falls back to the request, as before.
        using (var app = Host_(new RecordingHandler(), canonicalHost: ""))
        using (var scope = app.Services.CreateScope())
            Assert.Equal("http://evil.example", scope.ServiceProvider.GetRequiredService<IndexNowService>().SiteOrigin(forged));
    }

    [Fact]
    public async Task Scheduled_post_that_went_live_and_a_category_an_edit_left_are_both_submitted()
    {
        if (!TestDatabase.Available(_factory)) return;
        var handler = new RecordingHandler();
        using var app = Host_(handler, canonicalHost: Host);
        using var scope = app.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var admin = await sp.GetRequiredService<IUserRepository>().GetFirstAdminAsync();
        if (admin is null) return;
        var owner = await sp.GetRequiredService<SiteScope>().TaxonomyOwnerAsync(admin.Id);
        var categories = sp.GetRequiredService<ICategoryRepository>();
        var cs = app.Services.GetRequiredService<IConfiguration>().GetConnectionString("DefaultConnection");
        await using var conn = new SqlConnection(cs);

        var tag = Guid.NewGuid().ToString("N")[..8];
        var postId = Guid.NewGuid();
        var slug = "zz-indexnow-" + tag;
        try
        {
            var parent = new Category { Name = "zz parent " + tag, Slug = "zz-parent-" + tag, AuthorId = owner };
            parent.Id = await categories.CreateAsync(parent);
            var child = new Category { Name = "zz child " + tag, Slug = "zz-child-" + tag, AuthorId = owner, ParentId = parent.Id };
            child.Id = await categories.CreateAsync(child);
            var other = new Category { Name = "zz other " + tag, Slug = "zz-other-" + tag, AuthorId = owner };
            other.Id = await categories.CreateAsync(other);

            // Scheduled for a minute ago: live for readers, but nothing saved it, so only the job can send it.
            await conn.ExecuteAsync(@"INSERT INTO Posts (Id, Title, Slug, Html, Plaintext, Status, Visibility, Type, AuthorId, ScheduledAt, PublishedAt, CreatedAt, UpdatedAt)
                                      VALUES (@postId, @title, @slug, N'<p>Body</p>', N'Body', N'Scheduled', N'public', N'post', @author,
                                              DATEADD(MINUTE, -1, SYSUTCDATETIME()), DATEADD(MINUTE, -1, SYSUTCDATETIME()), SYSUTCDATETIME(), SYSUTCDATETIME());
                                      INSERT INTO PostCategories (PostId, CategoryId) VALUES (@postId, @cat);",
                new { postId, title = "zz indexnow " + tag, slug, author = admin.Id, cat = child.Id });

            var job = sp.GetServices<IScheduledJob>().OfType<IndexNowScheduledJob>().Single();
            var summary = await job.RunAsync(CancellationToken.None);
            Assert.StartsWith("Sent ", summary);
            var sent = handler.Bodies.Single(b => b.Contains(slug));
            Assert.Contains($"\"https://{Host}/{slug}\"", sent);
            Assert.Contains($"\"https://{Host}/\"", sent);
            Assert.Contains($"\"https://{Host}/category/{child.Slug}\"", sent);
            Assert.Contains($"\"https://{Host}/category/{parent.Slug}\"", sent);   // the parent's archive lists it too
            Assert.DoesNotContain(other.Slug, sent);

            // An edit moved the post from "child" to "other": both archives changed, so both are sent.
            handler.Bodies.Clear();
            var indexNow = sp.GetRequiredService<IndexNowService>();
            var after = new Post { Id = postId, Slug = slug, AuthorId = admin.Id, Status = PostStatus.Published, Categories = { other } };
            var before = new Post { Categories = { child } };
            await indexNow.SubmitPostAsync("https://" + Host, after, before);
            var edit = Assert.Single(handler.Bodies);
            Assert.Contains($"/category/{other.Slug}\"", edit);
            Assert.Contains($"/category/{child.Slug}\"", edit);
            Assert.Contains($"/category/{parent.Slug}\"", edit);

            // A post readers cannot see yet sends nothing.
            handler.Bodies.Clear();
            await indexNow.SubmitPostAsync("https://" + Host, new Post { Slug = slug, Status = PostStatus.Scheduled, ScheduledAt = DateTime.UtcNow.AddDays(1) });
            await indexNow.SubmitPostAsync("https://" + Host, new Post { Slug = slug, Status = PostStatus.Draft });
            Assert.Empty(handler.Bodies);
        }
        finally
        {
            await conn.ExecuteAsync("DELETE FROM PostCategories WHERE PostId = @postId; DELETE FROM Posts WHERE Id = @postId; DELETE FROM Categories WHERE Slug LIKE @p",
                new { postId, p = "zz-%-" + tag });
        }
    }

    private WebApplicationFactory<Program> Host_(RecordingHandler handler, string canonicalHost) =>
        _factory.WithWebHostBuilder(b =>
        {
            b.UseSetting("CanonicalHost", canonicalHost);
            b.ConfigureTestServices(s =>
            {
                s.AddHttpClient<IndexNowService>().ConfigurePrimaryHttpMessageHandler(() => handler);
                var real = s.Last(d => d.ServiceType == typeof(ISettingRepository));
                s.Add(new ServiceDescriptor(typeof(ISettingRepository), p => new IndexNowOn(
                    real.ImplementationInstance as ISettingRepository
                    ?? (ISettingRepository?)real.ImplementationFactory?.Invoke(p)
                    ?? (ISettingRepository)ActivatorUtilities.CreateInstance(p, real.ImplementationType!)), real.Lifetime));
            });
        });

    /// <summary>The real settings, with IndexNow switched on, copied so a cached settings object is never changed.</summary>
    private sealed class IndexNowOn(ISettingRepository inner) : ISettingRepository
    {
        public async Task<UserSettings> GetSettingsAsync(Guid userId)
        {
            var copy = System.Text.Json.JsonSerializer.Deserialize<UserSettings>(
                System.Text.Json.JsonSerializer.Serialize(await inner.GetSettingsAsync(userId)))!;
            copy.IndexNowEnabled = true;
            copy.IndexNowApiKey = "0123456789abcdef0123456789abcdef";
            return copy;
        }
        public Task SaveSettingsAsync(Guid userId, UserSettings settings) => throw new InvalidOperationException("Not in this test.");
        public Task DismissOnboardingAsync(Guid userId) => inner.DismissOnboardingAsync(userId);
        public Task CompleteOnboardingTaskAsync(Guid userId, string taskId) => inner.CompleteOnboardingTaskAsync(userId, taskId);
        public Task<bool> IsInstalledAsync() => inner.IsInstalledAsync();
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<string> Bodies { get; } = new();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            lock (Bodies) Bodies.Add(body);
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        }
    }
}

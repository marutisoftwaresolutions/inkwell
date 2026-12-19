using System.Diagnostics;
using System.Net;
using Dapper;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;

namespace Blog.Tests;

/// <summary>
/// How many SQL commands a public page runs. On 2026-12-13 the home page ran 27, a post page 28 and an
/// unchanged post (answered 304) 11: the site settings alone were read seven times per page. A per-request
/// memo in the settings, user, category, tag and theme repositories brought them to 12, 15 and 8. Counted from
/// SqlClient's own diagnostic events, for this request only (an async-local marker keeps background
/// jobs out of the count), so a change that adds a query to every page shows up here.
/// </summary>
public class PublicPageQueryBudgetTests : IClassFixture<WebApplicationFactory<Program>>, IDisposable
{
    private static readonly AsyncLocal<bool> Counting = new();
    private readonly WebApplicationFactory<Program> _factory;
    private readonly ITestOutputHelper _out;
    private readonly List<string> _commands = new();
    private readonly IDisposable _subscription;

    public PublicPageQueryBudgetTests(WebApplicationFactory<Program> factory, ITestOutputHelper output)
    {
        _factory = factory;
        _out = output;
        _subscription = DiagnosticListener.AllListeners.Subscribe(new ListenerObserver(this));
    }

    public void Dispose() => _subscription.Dispose();

    private sealed class ListenerObserver(PublicPageQueryBudgetTests owner) : IObserver<DiagnosticListener>
    {
        public void OnNext(DiagnosticListener listener)
        {
            if (listener.Name != "SqlClientDiagnosticListener") return;
            listener.Subscribe(new EventObserver(owner));
        }
        public void OnCompleted() { }
        public void OnError(Exception error) { }
    }

    private sealed class EventObserver(PublicPageQueryBudgetTests owner) : IObserver<KeyValuePair<string, object?>>
    {
        public void OnNext(KeyValuePair<string, object?> e)
        {
            if (!Counting.Value || !e.Key.EndsWith("WriteCommandBefore", StringComparison.Ordinal)) return;
            var text = e.Value?.GetType().GetProperty("Command")?.GetValue(e.Value) is SqlCommand c ? c.CommandText : "?";
            lock (owner._commands) owner._commands.Add(System.Text.RegularExpressions.Regex.Replace(text, @"\s+", " ").Trim());
        }
        public void OnCompleted() { }
        public void OnError(Exception error) { }
    }

    private async Task<(HttpStatusCode Status, int Commands)> Count(HttpClient client, string path, Action<HttpRequestMessage>? setup = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        setup?.Invoke(request);
        lock (_commands) _commands.Clear();
        Counting.Value = true;
        HttpResponseMessage response;
        try { response = await client.SendAsync(request); }
        finally { Counting.Value = false; }
        List<string> seen;
        lock (_commands) seen = _commands.ToList();
        _out.WriteLine($"{path}: {seen.Count} commands");
        foreach (var group in seen.GroupBy(c => c.Length > 110 ? c[..110] : c).OrderByDescending(g => g.Count()))
            _out.WriteLine($"   {group.Count()}x {group.Key}");
        return (response.StatusCode, seen.Count);
    }

    /// <summary>The most commands each kind of page may run. Raising one needs a reason.</summary>
    public const int HomeBudget = 12, PostBudget = 15, UnchangedPostBudget = 8;

    [Fact]
    public async Task Public_pages_stay_within_their_query_budget()
    {
        if (!TestDatabase.Available(_factory)) { _out.WriteLine("Database unavailable; skipping."); return; }
        _factory.Server.PreserveExecutionContext = true;   // so the async-local marker reaches the request
        var cs = _factory.Services.GetRequiredService<IConfiguration>().GetConnectionString("DefaultConnection")!;
        await using var conn = new SqlConnection(cs);
        var slug = await conn.ExecuteScalarAsync<string?>(
            "SELECT TOP 1 Slug FROM Posts WHERE Status = 'Published' AND PublishedAt <= SYSUTCDATETIME() AND (Visibility IS NULL OR Visibility <> 'unlisted') ORDER BY PublishedAt DESC");
        if (slug is null) { _out.WriteLine("No published post; skipping."); return; }

        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await client.GetAsync("/");            // warm-up: first-request caches, view compilation
        await client.GetAsync("/" + slug);

        var home = await Count(client, "/");
        var post = await Count(client, "/" + slug);
        var first = await client.GetAsync("/" + slug);
        var etag = first.Headers.ETag;
        var unchanged = await Count(client, "/" + slug, r => { if (etag is not null) r.Headers.IfNoneMatch.Add(etag); });

        Assert.Equal(HttpStatusCode.OK, home.Status);
        Assert.Equal(HttpStatusCode.OK, post.Status);
        Assert.True(home.Commands <= HomeBudget, $"The home page ran {home.Commands} commands; the budget is {HomeBudget}.");
        Assert.True(post.Commands <= PostBudget, $"A post page ran {post.Commands} commands; the budget is {PostBudget}.");
        if (etag is not null)
        {
            Assert.Equal(HttpStatusCode.NotModified, unchanged.Status);
            Assert.True(unchanged.Commands <= UnchangedPostBudget, $"An unchanged post (304) ran {unchanged.Commands} commands; the budget is {UnchangedPostBudget}.");
        }
    }
}

/// <summary>The per-request memo never serves a stale value after a write in the same request, and never shares an object between callers.</summary>
public class RepositoryMemoTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;
    private readonly ITestOutputHelper _out;

    public RepositoryMemoTests(WebApplicationFactory<Program> factory, ITestOutputHelper output)
    {
        _factory = factory;
        _out = output;
    }

    [Theory]
    [InlineData("SettingRepository.cs", "SaveSettingsAsync")]
    [InlineData("UserRepository.cs", "SetSessionsValidFromAsync", "UpdatePasswordHashAsync", "CreateAsync", "UpdateAsync", "BackfillMissingSlugsAsync", "DeleteAsync", "EnableTwoFactorAsync", "DisableTwoFactorAsync", "SaveRecoveryHashesAsync", "TryAdvanceTwoFactorStepAsync")]
    [InlineData("CategoryRepository.cs", "CreateAsync", "UpdateAsync", "SetParentAsync", "SetDescriptionAsync", "DeleteAsync")]
    [InlineData("TagRepository.cs", "GetOrCreateAsync", "CreateAsync", "SetDescriptionAsync", "DeleteAsync")]
    [InlineData("CustomThemeSettingRepository.cs", "SaveAllAsync", "SeedDefaultsAsync")]
    public void Every_write_in_a_memoised_repository_clears_or_refreshes_the_memo(string file, params string[] writes)
    {
        var source = File.ReadAllText(Path.Combine(ListingHeadingSourceTests.RepoRoot(), "Blog.Infrastructure", "Data", "Repositories", file));
        // Every method that writes is in the list: a new write method must be added there, and clear the memo.
        var writing = System.Text.RegularExpressions.Regex.Matches(source, @"public async Task(?:<[^>]+>)? (\w+)\([^)]*\)\s*\{(?<body>(?:(?!\n    public ).)*?)\n    \}", System.Text.RegularExpressions.RegexOptions.Singleline)
            .Where(m => System.Text.RegularExpressions.Regex.IsMatch(m.Groups["body"].Value, @"\b(INSERT|UPDATE|DELETE|MERGE)\b"))
            .Select(m => m.Groups[1].Value).Distinct().ToList();
        foreach (var name in writing) Assert.Contains(name, writes);
        foreach (var name in writes)
        {
            var start = source.IndexOf($" {name}(", StringComparison.Ordinal);
            Assert.True(start > 0, $"{file}: {name} not found.");
            var body = source[start..];
            body = body[..body.IndexOf("\n    }", StringComparison.Ordinal)];
            Assert.True(body.Contains("Changed();") || body.Contains("_json[userId] = json;"), $"{file}: {name} writes but does not clear the memo.");
        }
    }

    [Fact]
    public async Task A_saved_setting_is_read_back_at_once_and_callers_get_their_own_copy()
    {
        if (!TestDatabase.Available(_factory)) { _out.WriteLine("Database unavailable; skipping."); return; }
        using var scope = _factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<Blog.Core.Interfaces.IUserRepository>();
        var settings = scope.ServiceProvider.GetRequiredService<Blog.Core.Interfaces.ISettingRepository>();
        var admin = await users.GetFirstAdminAsync();
        if (admin is null) { _out.WriteLine("No admin; skipping."); return; }
        Assert.Same(admin, await users.GetFirstAdminAsync());   // asked once per request

        var first = await settings.GetSettingsAsync(admin.Id);
        var original = first.SiteName;
        first.SiteName = "changed but never saved";
        var second = await settings.GetSettingsAsync(admin.Id);
        Assert.Equal(original, second.SiteName);                 // a caller's unsaved change does not leak to the next
        Assert.NotSame(first, second);

        try
        {
            second.SiteName = original + " (memo check)";
            await settings.SaveSettingsAsync(admin.Id, second);
            Assert.Equal(original + " (memo check)", (await settings.GetSettingsAsync(admin.Id)).SiteName);   // the write is seen at once
        }
        finally
        {
            var restore = await settings.GetSettingsAsync(admin.Id);
            restore.SiteName = original;
            await settings.SaveSettingsAsync(admin.Id, restore);
        }
    }
}

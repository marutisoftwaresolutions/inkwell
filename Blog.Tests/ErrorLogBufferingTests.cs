using Blog.Core.Domain;
using Blog.Core.Interfaces;
using Blog.Web.Services;
using Dapper;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Xunit.Abstractions;

namespace Blog.Tests;

/// <summary>
/// A 4xx no longer costs a database write on the request: it is counted in memory per error signature and
/// written in a batch. And the Error Monitor no longer grows for ever: signatures not seen for 90 days go.
/// </summary>
public class ErrorLogRecorderTests
{
    private sealed class RecordingRepository : IErrorLogRepository
    {
        public List<ErrorLogBatchItem> Written { get; } = new();
        public Task<int> RecordBatchAsync(IReadOnlyList<ErrorLogBatchItem> items) { lock (Written) Written.AddRange(items); return Task.FromResult(items.Count); }
        public Task<bool> RecordAsync(ErrorLog entry) => throw new InvalidOperationException("A 4xx must not be written on the request.");
        public Task<(IReadOnlyList<ErrorLog> Items, int Total)> GetPagedAsync(int page, int pageSize, int? statusCode = null, string? search = null) => throw new NotSupportedException();
        public Task<ErrorStats> GetStatsAsync() => throw new NotSupportedException();
        public Task<int> PruneAsync(DateTime lastSeenBeforeUtc, TimeSpan budget) => throw new NotSupportedException();
    }

    private static (ErrorLogRecorder Recorder, RecordingRepository Repo) Build()
    {
        var repo = new RecordingRepository();
        var services = new ServiceCollection().AddScoped<IErrorLogRepository>(_ => repo).BuildServiceProvider();
        return (new ErrorLogRecorder(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<ErrorLogRecorder>.Instance), repo);
    }

    private static ErrorLog Entry(string fingerprint, string path) => new() { Fingerprint = fingerprint, StatusCode = 404, Method = "GET", Path = path };

    [Fact]
    public async Task Repeats_of_one_signature_become_one_row_with_their_count_and_their_time_span()
    {
        var (recorder, repo) = Build();
        var t0 = DateTime.UtcNow;   // the recorder compares with the time of its last flush, which is real time
        for (var i = 0; i < 25; i++) recorder.Record(Entry("a", "/wp-login.php"), t0.AddSeconds(i % 20));
        recorder.Record(Entry("b", "/old-page"), t0.AddSeconds(5));
        Assert.Empty(repo.Written);   // nothing written while the flush is not due

        await recorder.FlushAsync();
        Assert.Equal(2, repo.Written.Count);
        var a = repo.Written.Single(w => w.Entry.Fingerprint == "a");
        Assert.Equal(25, a.Count);
        Assert.Equal(t0, a.FirstSeenUtc);
        Assert.Equal(1, repo.Written.Single(w => w.Entry.Fingerprint == "b").Count);
        Assert.Equal(0, recorder.PendingCount);

        await recorder.FlushAsync();   // a second flush with nothing waiting writes nothing
        Assert.Equal(2, repo.Written.Count);
    }

    private sealed class StuckRepository : IErrorLogRepository
    {
        public TaskCompletionSource Release { get; } = new();
        public int Written;
        public async Task<int> RecordBatchAsync(IReadOnlyList<ErrorLogBatchItem> items) { await Release.Task; Interlocked.Add(ref Written, items.Count); return items.Count; }
        public Task<bool> RecordAsync(ErrorLog entry) => throw new NotSupportedException();
        public Task<(IReadOnlyList<ErrorLog> Items, int Total)> GetPagedAsync(int page, int pageSize, int? statusCode = null, string? search = null) => throw new NotSupportedException();
        public Task<ErrorStats> GetStatsAsync() => throw new NotSupportedException();
        public Task<int> PruneAsync(DateTime lastSeenBeforeUtc, TimeSpan budget) => throw new NotSupportedException();
    }

    [Fact]
    public async Task While_the_database_is_slow_the_buffer_stops_growing_at_its_limit_and_known_signatures_still_count()
    {
        // A scan of made-up addresses while the database is slow: the flush that drains the buffer is stuck, so
        // the buffer must stop at its limit instead of taking the server's memory.
        var repo = new StuckRepository();
        var services = new ServiceCollection().AddScoped<IErrorLogRepository>(_ => repo).BuildServiceProvider();
        var recorder = new ErrorLogRecorder(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<ErrorLogRecorder>.Instance);

        for (var i = 0; i < ErrorLogRecorder.Capacity * 3; i++) recorder.Record(Entry("scan-" + i, "/probe-" + i));
        // The first threshold flush took up to FlushThreshold signatures and is now waiting on the database.
        Assert.True(recorder.PendingCount <= ErrorLogRecorder.Capacity, $"{recorder.PendingCount} signatures waiting; the limit is {ErrorLogRecorder.Capacity}.");

        recorder.Record(Entry("scan-" + (ErrorLogRecorder.Capacity * 3 - 1), "/probe-last"));   // already waiting: counted, not dropped

        repo.Release.SetResult();
        await recorder.FlushAsync();
        Assert.Equal(0, recorder.PendingCount);
        Assert.True(repo.Written <= ErrorLogRecorder.Capacity + ErrorLogRecorder.FlushThreshold);
    }

    [Fact]
    public void The_request_path_buffers_4xx_and_writes_only_server_errors_at_once()
    {
        var source = File.ReadAllText(Path.Combine(ListingHeadingSourceTests.RepoRoot(), "Blog.Web", "Services", "ErrorLogService.cs"));
        var record = source[source.IndexOf("public async Task RecordAsync(", StringComparison.Ordinal)..];
        var buffer = record.IndexOf("_buffer.Record(entry);", StringComparison.Ordinal);
        var write = record.IndexOf("await _repo.RecordAsync(entry);", StringComparison.Ordinal);
        Assert.True(buffer > 0 && write > buffer);
        Assert.Contains("if (statusCode < 500)", record[..buffer]);

        var program = File.ReadAllText(Path.Combine(ListingHeadingSourceTests.RepoRoot(), "Blog.Web", "Program.cs"));
        Assert.Contains("AddSingleton<Blog.Web.Services.ErrorLogRecorder>()", program);
        Assert.Contains("GetRequiredService<Blog.Web.Services.ErrorLogRecorder>().FlushAsync()", program);   // written on shutdown
        Assert.Contains("Jobs.ErrorLogRetentionJob>()", program);
    }
}

public class ErrorLogDatabaseTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;
    private readonly ITestOutputHelper _out;

    public ErrorLogDatabaseTests(WebApplicationFactory<Program> factory, ITestOutputHelper output)
    {
        _factory = factory;
        _out = output;
    }

    [Fact]
    public async Task Not_found_pages_are_counted_in_one_write_and_old_signatures_are_pruned()
    {
        if (!TestDatabase.Available(_factory)) { _out.WriteLine("Database unavailable; skipping."); return; }
        var cs = _factory.Services.GetRequiredService<IConfiguration>().GetConnectionString("DefaultConnection")!;
        await using var conn = new SqlConnection(cs);
        var tag = Guid.NewGuid().ToString("N")[..10];
        var path = "/zz-missing-" + tag;
        try
        {
            var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
            for (var i = 0; i < 7; i++) Assert.Equal(System.Net.HttpStatusCode.NotFound, (await client.GetAsync(path)).StatusCode);

            // Nothing is written while the requests are served.
            Assert.Equal(0, await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM ErrorLogs WHERE Path = @path", new { path }));

            await _factory.Services.GetRequiredService<ErrorLogRecorder>().FlushAsync();
            var count = await conn.ExecuteScalarAsync<int?>("SELECT OccurrenceCount FROM ErrorLogs WHERE Path = @path", new { path });
            Assert.Equal(7, count);

            // A second batch adds to the same row.
            for (var i = 0; i < 3; i++) await client.GetAsync(path);
            await _factory.Services.GetRequiredService<ErrorLogRecorder>().FlushAsync();
            Assert.Equal(10, await conn.ExecuteScalarAsync<int>("SELECT OccurrenceCount FROM ErrorLogs WHERE Path = @path", new { path }));

            // Pruning removes a signature not seen within the window and keeps one that was.
            await conn.ExecuteAsync("UPDATE ErrorLogs SET LastSeenAt = DATEADD(DAY, -120, SYSUTCDATETIME()) WHERE Path = @path", new { path });
            var repo = _factory.Services.CreateScope().ServiceProvider.GetRequiredService<IErrorLogRepository>();
            var removed = await repo.PruneAsync(DateTime.UtcNow.AddDays(-Blog.Web.Services.Jobs.ErrorLogRetentionJob.KeepDays), TimeSpan.FromSeconds(30));
            Assert.True(removed >= 1);
            Assert.Equal(0, await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM ErrorLogs WHERE Path = @path", new { path }));
        }
        finally
        {
            await conn.ExecuteAsync("DELETE FROM ErrorLogs WHERE Path = @path", new { path });
        }
    }
}

/// <summary>Backups can be made on a schedule, not only when someone presses the button.</summary>
public class BackupScheduleTests
{
    private static readonly DateTime Now = new(2026, 12, 13, 12, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(null, 0)]
    [InlineData(0, 0)]
    [InlineData(-3, 0)]
    [InlineData(7, 7)]
    [InlineData(5000, Blog.Core.Services.BackupSchedule.MaxDays)]
    public void The_interval_is_off_unless_it_is_a_positive_number(int? configured, int expected) =>
        Assert.Equal(expected, Blog.Core.Services.BackupSchedule.Normalize(configured));

    [Fact]
    public void A_backup_is_due_when_the_newest_is_as_old_as_the_interval_or_there_is_none()
    {
        Assert.False(Blog.Core.Services.BackupSchedule.IsDue(0, null, Now));                       // off
        Assert.True(Blog.Core.Services.BackupSchedule.IsDue(7, null, Now));                        // never backed up
        Assert.False(Blog.Core.Services.BackupSchedule.IsDue(7, Now.AddDays(-6.9), Now));
        Assert.True(Blog.Core.Services.BackupSchedule.IsDue(7, Now.AddDays(-7), Now));
        Assert.Equal(Now.AddDays(4), Blog.Core.Services.BackupSchedule.NextDue(7, Now.AddDays(-3), Now));
        Assert.Null(Blog.Core.Services.BackupSchedule.NextDue(0, Now.AddDays(-3), Now));
    }

    [Fact]
    public void The_job_makes_one_when_due_and_the_screen_says_whether_the_schedule_is_on()
    {
        var root = ListingHeadingSourceTests.RepoRoot();
        var job = File.ReadAllText(Path.Combine(root, "Blog.Web", "Services", "Jobs", "BackupJob.cs"));
        Assert.Contains("BackupSchedule.IsDue(_backups.Paths.EveryDays, newest, DateTime.UtcNow)", job);
        Assert.Contains("f.Problem is null", job);                     // a damaged file does not count as a backup
        Assert.Contains("new BackupRequest(false,", job);              // page views left out, as by default
        Assert.Contains("automatic, every", job);                      // the audit entry says it was automatic
        Assert.Contains("\"Backups:EveryDays\"", File.ReadAllText(Path.Combine(root, "Blog.Web", "Program.cs")));
        var view = File.ReadAllText(Path.Combine(root, "Blog.Web", "Views", "Backups", "Index.cshtml"));
        Assert.Contains("Automatic backups are off.", view);
        Assert.Contains("Backups:EveryDays", File.ReadAllText(Path.Combine(root, "README.md")));
    }
}

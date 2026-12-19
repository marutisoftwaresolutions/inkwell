using Blog.Core.Interfaces;

namespace Blog.Web.Services.Jobs;

/// <summary>
/// Nightly prune of the Error Monitor. Every distinct address a scanner tries becomes an error
/// signature, and until 2026-12-13 nothing ever removed one, so the table (with stack traces of up to
/// 8,000 characters) grew for as long as the site was up and went into every backup. A signature not
/// seen for <see cref="KeepDays"/> days is removed; one that keeps happening keeps its row and count.
/// Deleted in short batches within a time budget, like the page-view prune.
/// </summary>
public sealed class ErrorLogRetentionJob : IScheduledJob
{
    public const int KeepDays = 90;
    public static readonly TimeSpan Budget = TimeSpan.FromMinutes(5);

    private readonly IErrorLogRepository _errors;
    public ErrorLogRetentionJob(IErrorLogRepository errors) => _errors = errors;

    public string Name => "error-log-retention";
    public TimeSpan Interval => TimeSpan.FromHours(24);

    public async Task<string> RunAsync(CancellationToken cancellationToken)
    {
        var removed = await _errors.PruneAsync(DateTime.UtcNow.AddDays(-KeepDays), Budget);
        return $"Removed {removed} error signature(s) not seen for {KeepDays} days.";
    }
}

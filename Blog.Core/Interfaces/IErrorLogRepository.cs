using Blog.Core.Domain;

namespace Blog.Core.Interfaces;

public interface IErrorLogRepository
{
    /// <summary>Upsert by Fingerprint: inserts a new group or increments an existing group's count
    /// and refreshes its last-seen time / latest details. Returns true if this was a brand-new error
    /// signature (first occurrence) — used to fire a one-time notification, not spam on repeats.</summary>
    Task<bool> RecordAsync(ErrorLog entry);

    /// <summary>Paged listing of error groups. Ordered most-frequent/most-recent first.</summary>
    Task<(IReadOnlyList<ErrorLog> Items, int Total)> GetPagedAsync(
        int page, int pageSize, int? statusCode = null, string? search = null);

    Task<ErrorStats> GetStatsAsync();

    /// <summary>
    /// Writes signatures collected in memory (ErrorLogRecorder): each is added, or its count raised by how many
    /// times it was seen, in one connection. Returns how many signatures were new.
    /// </summary>
    Task<int> RecordBatchAsync(IReadOnlyList<ErrorLogBatchItem> items);

    /// <summary>Removes signatures last seen before the cut-off, in short batches, stopping when the budget is spent. Returns the rows removed.</summary>
    Task<int> PruneAsync(DateTime lastSeenBeforeUtc, TimeSpan budget);
}

/// <summary>One error signature as collected in memory: its latest details, how often it was seen, and when first and last.</summary>
public sealed record ErrorLogBatchItem(ErrorLog Entry, int Count, DateTime FirstSeenUtc, DateTime LastSeenUtc);

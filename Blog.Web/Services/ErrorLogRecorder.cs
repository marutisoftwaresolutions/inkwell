using System.Collections.Concurrent;
using Blog.Core.Domain;
using Blog.Core.Interfaces;

namespace Blog.Web.Services;

/// <summary>
/// Collects "not found" and other 4xx errors in memory and writes them to the Error Monitor in batches.
/// Every 4xx used to be a database write on the request that caused it, so a scanner walking thousands
/// of made-up addresses turned each probe into a write (the architecture rule allows no write per
/// request on the public path). Now a request only adds to, or counts up, an entry for its error
/// signature; one flush at a time writes each signature once, with how many times it was seen, at most
/// every <see cref="FlushInterval"/>.
///
/// Same shape as <see cref="TrafficRecorder"/>: triggered from the request path, single-flight,
/// fire-and-forget into its own scope, bounded, fail-open. The trade-offs: the Error Monitor is up to
/// half a minute behind; once <see cref="Capacity"/> signatures are waiting, new ones are dropped (and
/// counted) until the next flush; what is buffered when the process dies is lost. Server errors (5xx)
/// do not come here: they are rare, carry the exception, and may send an alert, so they are written at once.
/// </summary>
public sealed class ErrorLogRecorder
{
    public static readonly TimeSpan FlushInterval = TimeSpan.FromSeconds(30);
    public const int FlushThreshold = 1_000;
    public const int Capacity = 5_000;

    private sealed class Pending
    {
        public required ErrorLog Latest;
        public int Count;
        public DateTime FirstSeenUtc;
        public DateTime LastSeenUtc;
    }

    private readonly ConcurrentDictionary<string, Pending> _pending = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _flushGate = new(1, 1);
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<ErrorLogRecorder> _log;
    private DateTime _lastFlushUtc = DateTime.UtcNow;
    private long _dropped;

    public ErrorLogRecorder(IServiceScopeFactory scopes, ILogger<ErrorLogRecorder> log)
    {
        _scopes = scopes;
        _log = log;
    }

    /// <summary>Signatures waiting for the next flush.</summary>
    public int PendingCount => _pending.Count;

    /// <summary>Counts one occurrence of the entry's signature. Never touches the database, never throws.</summary>
    public void Record(ErrorLog entry, DateTime? nowUtc = null)
    {
        try
        {
            var now = nowUtc ?? DateTime.UtcNow;
            if (_pending.TryGetValue(entry.Fingerprint, out var existing))
            {
                lock (existing)
                {
                    existing.Count++;
                    existing.LastSeenUtc = now;
                    existing.Latest = entry;
                }
            }
            else if (_pending.Count >= Capacity)
            {
                Interlocked.Increment(ref _dropped);
            }
            else
            {
                var added = _pending.GetOrAdd(entry.Fingerprint, _ => new Pending { Latest = entry, Count = 0, FirstSeenUtc = now, LastSeenUtc = now });
                lock (added)
                {
                    added.Count++;
                    added.LastSeenUtc = now;
                    added.Latest = entry;
                }
            }
            FlushIfDue(now);
        }
        catch (Exception ex) { _log.LogDebug(ex, "Error log buffering failed (non-fatal)."); }
    }

    private void FlushIfDue(DateTime now)
    {
        if (_pending.Count < FlushThreshold && now - _lastFlushUtc < FlushInterval) return;
        if (!_flushGate.Wait(0)) return;   // a flush is already running
        _ = RunFlushAsync();
    }

    private async Task RunFlushAsync()
    {
        try { await FlushCoreAsync(); }
        catch (Exception ex) { _log.LogWarning(ex, "Writing buffered errors to the Error Monitor failed (non-fatal)."); }
        finally
        {
            _lastFlushUtc = DateTime.UtcNow;
            _flushGate.Release();
        }
    }

    /// <summary>Writes everything now. Used on shutdown and by tests; waits for a running flush.</summary>
    public async Task FlushAsync()
    {
        await _flushGate.WaitAsync();
        try { await FlushCoreAsync(); }
        catch (Exception ex) { _log.LogWarning(ex, "Writing buffered errors to the Error Monitor failed (non-fatal)."); }
        finally
        {
            _lastFlushUtc = DateTime.UtcNow;
            _flushGate.Release();
        }
    }

    private async Task FlushCoreAsync()
    {
        var batch = new List<ErrorLogBatchItem>();
        foreach (var key in _pending.Keys.ToList())
        {
            if (!_pending.TryRemove(key, out var item)) continue;
            lock (item) batch.Add(new ErrorLogBatchItem(item.Latest, item.Count, item.FirstSeenUtc, item.LastSeenUtc));
        }
        var dropped = Interlocked.Exchange(ref _dropped, 0);
        if (dropped > 0)
            _log.LogWarning("The error buffer was full; {Dropped} occurrence(s) of new error signatures were not recorded.", dropped);
        if (batch.Count == 0) return;

        using var scope = _scopes.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IErrorLogRepository>().RecordBatchAsync(batch);
    }
}

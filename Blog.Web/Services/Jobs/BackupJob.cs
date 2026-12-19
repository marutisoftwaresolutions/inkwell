using Blog.Core.Domain;
using Blog.Core.Interfaces;
using Blog.Core.Services;
using Blog.Web.Services.Backups;

namespace Blog.Web.Services.Jobs;

/// <summary>
/// Makes the backup an admin queued from Admin → Backups (ADR-0019), or an automatic one when
/// <c>Backups:EveryDays</c> is set and the newest backup is that old (BackupSchedule), then applies
/// retention. Checks every minute and does nothing when neither is due. A backup runs inside the scheduler rather
/// than a request because a large site takes longer than a request should; while it runs, other jobs
/// wait for the next tick.
/// </summary>
public sealed class BackupJob : IScheduledJob
{
    private readonly BackupService _backups;
    private readonly AuditService _audit;

    public BackupJob(BackupService backups, AuditService audit)
    {
        _backups = backups;
        _audit = audit;
    }

    public string Name => "backup";
    public TimeSpan Interval => TimeSpan.FromMinutes(1);

    public async Task<string> RunAsync(CancellationToken cancellationToken)
    {
        _backups.RemoveStalePartials();
        var request = _backups.TakeRequest();
        var automatic = false;
        if (request is null)
        {
            var newest = _backups.List().Where(f => f.Problem is null).Select(f => (DateTime?)f.CreatedAtUtc).DefaultIfEmpty(null).Max();
            if (!BackupSchedule.IsDue(_backups.Paths.EveryDays, newest, DateTime.UtcNow))
                return _backups.Paths.EveryDays > 0 ? "No backup queued; the next automatic one is not due yet." : "No backup queued.";
            // Page views stay out of an automatic backup, as they do by default when one is made by hand.
            request = new BackupRequest(false, Guid.Empty, "Automatic backup", DateTime.UtcNow);
            automatic = true;
        }

        var (name, manifest) = await _backups.CreateAsync(request.IncludeAnalytics, cancellationToken);
        var removed = _backups.Prune();

        var rows = manifest.Tables.Values.Sum();
        await _audit.LogAsync(AuditActions.BackupCreated, "Backup", name, name,
            newValues: $"{rows} rows in {manifest.Tables.Count} tables, {manifest.MediaFiles} media files" +
                       (manifest.IncludesAnalytics ? ", page views included" : "") +
                       (automatic ? $"; automatic, every {_backups.Paths.EveryDays} day(s)" : ""),
            userIdOverride: request.RequestedBy, userNameOverride: request.RequestedByName);

        return $"Wrote {name}: {rows} rows, {manifest.MediaFiles} media files; removed {removed.Count} old backup(s).";
    }
}

namespace Blog.Core.Services;

/// <summary>
/// When an automatic backup is due. Until 2026-12-13 a backup was made only when an administrator
/// pressed the button, so a site was exactly as safe as the last time somebody remembered. With
/// <c>Backups:EveryDays</c> set, the backup job makes one when the newest backup on the server (made by
/// hand or automatically) is that many days old, or when there is none. Pure.
/// </summary>
public static class BackupSchedule
{
    public const int MaxDays = 365;

    /// <summary>The configured interval, or 0 for "off". Anything not a positive number is off.</summary>
    public static int Normalize(int? everyDays) => everyDays is > 0 ? Math.Min(everyDays.Value, MaxDays) : 0;

    public static bool IsDue(int everyDays, DateTime? newestBackupUtc, DateTime nowUtc) =>
        everyDays > 0 && (newestBackupUtc is null || nowUtc - newestBackupUtc.Value >= TimeSpan.FromDays(everyDays));

    /// <summary>When the next automatic backup falls due, for the Backups screen; null when the schedule is off.</summary>
    public static DateTime? NextDue(int everyDays, DateTime? newestBackupUtc, DateTime nowUtc) =>
        everyDays <= 0 ? null : newestBackupUtc is null ? nowUtc : newestBackupUtc.Value.AddDays(everyDays);
}

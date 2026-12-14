using System.Globalization;
using Microsoft.Extensions.Configuration;
using ReleaseMgmt.Infrastructure.Backup;

namespace ReleaseMgmt.Infrastructure.Offboarding;

/// <summary>
/// REOS-205: tenant export, deletion and offboarding settings (docs/OFFBOARDING.md). Every key is optional and every value is a PRODUCT DECISION built to a provisional default (Q-205, "say if wrong"):
/// <c>Offboarding:Enabled</c> (false: nothing here runs, no endpoint answers, so a self-hosted install is unaffected), <c>Offboarding:RetentionDays</c> (30: days between the recorded deletion request and the earliest
/// deletion, a cooling-off period the customer can cancel in), <c>Offboarding:BackupWindowDays</c> (35: backups made before the deletion age out within this many days; never below the backups' own retention, which
/// is 30 days for the nightly set, D3), <c>Offboarding:ExportDownloadDays</c> (30: how long a finished export can be downloaded before its file is deleted), <c>Retention:AuditYears</c> (7, decision 8: the tenant's
/// audit rows are kept this long after the deletion), <c>Offboarding:ExportDirectory</c> (where export files go when residency is off; with residency on they live inside the tenant's region).
/// A bad value stops the start naming the key (fail fast: a typo must not shorten a retention period).
/// </summary>
public sealed record OffboardingOptions(bool Enabled, int RetentionDays, int BackupWindowDays, int ExportDownloadDays, int AuditRetentionYears, string? ExportDirectory)
{
    public const int DefaultRetentionDays = 30, DefaultBackupWindowDays = 35, DefaultExportDownloadDays = 30, DefaultAuditYears = 7;

    /// <summary>The smallest backup window that is true: the nightly backups are kept this many days (BackupRunner), so a deletion's backups cannot age out sooner.</summary>
    public static int MinimumBackupWindowDays => (int)Math.Ceiling(BackupRunner.NightlyRetention.TotalDays);

    public static OffboardingOptions Default { get; } = new(false, DefaultRetentionDays, DefaultBackupWindowDays, DefaultExportDownloadDays, DefaultAuditYears, null);

    public static OffboardingOptions From(IConfiguration c)
    {
        int Int(string key, int fallback, int min, int max)
        {
            var raw = c[key];
            if (string.IsNullOrWhiteSpace(raw)) return fallback;
            if (!int.TryParse(raw.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var v) || v < min || v > max) throw new InvalidOperationException($"{key} is '{raw}'. Use a whole number from {min} to {max} (default {fallback}).");
            return v;
        }
        var backup = Int("Offboarding:BackupWindowDays", DefaultBackupWindowDays, 1, 3650);
        if (backup < MinimumBackupWindowDays)
            throw new InvalidOperationException($"Offboarding:BackupWindowDays is {backup}, but backups are kept {MinimumBackupWindowDays} days (BackupRunner.NightlyRetention): a window shorter than the backups' own retention would promise a deletion the system does not deliver.");
        var dir = c["Offboarding:ExportDirectory"];
        return new(c.GetValue("Offboarding:Enabled", false), Int("Offboarding:RetentionDays", DefaultRetentionDays, 0, 3650), backup, Int("Offboarding:ExportDownloadDays", DefaultExportDownloadDays, 1, 365),
            Int("Retention:AuditYears", DefaultAuditYears, 0, 50), string.IsNullOrWhiteSpace(dir) ? null : Path.GetFullPath(dir));
    }
}

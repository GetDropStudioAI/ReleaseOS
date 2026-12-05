using System.Text.Json;
using Microsoft.Data.Sqlite;
using ReleaseMgmt.Infrastructure.Residency;

namespace ReleaseMgmt.DrDrill;

/// <summary>REOS-204. The restore drill per region against the stated (provisional) recovery objectives; <c>DR_REGION_REPORT=&lt;file&gt;</c> writes the results as JSON.</summary>
public class RegionalRecoveryDrillTests
{
    private static readonly RecoveryObjectives Objectives = new(RecoveryObjectives.DefaultRpoSeconds, RecoveryObjectives.DefaultRtoSeconds);

    [Theory]
    [InlineData("us")]
    [InlineData("eu")]
    public async Task A_region_is_restored_from_its_own_backups_within_the_stated_objectives_and_writes_nothing_outside_itself(string region)
    {
        var scratch = Path.Combine(Path.GetTempPath(), "reos-region-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var result = await RegionalRecoveryDrill.RunAsync(region, scratch, Objectives);
            var md = result.ToMarkdown();
            Console.WriteLine(md);
            if (Environment.GetEnvironmentVariable("DR_REGION_REPORT") is { Length: > 0 } path)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
                File.WriteAllText(path + "." + region + ".json", JsonSerializer.Serialize(result.ToJson(), new JsonSerializerOptions { WriteIndented = true }));
            }
            Assert.True(result.Passed, md);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Environment.GetEnvironmentVariable("DR_KEEP") != "1") DisasterRecoveryDrill.DeleteWithRetry(scratch);
        }
    }

    [Fact]
    public void The_drill_can_fail_a_result_that_misses_an_objective()   // a drill that cannot fail proves nothing
    {
        List<StepTiming> steps = []; List<Check> ok = [new("x", true, "")];
        Assert.True(new RegionalResult("eu", 10, 899, 5, 900, Objectives, steps, ok).Passed);
        Assert.False(new RegionalResult("eu", 1801, 899, 5, 900, Objectives, steps, ok).Passed);            // too slow
        Assert.False(new RegionalResult("eu", 10, 1201, 5, 900, Objectives, steps, ok).Passed);              // lost more than the objective
        Assert.False(new RegionalResult("eu", 10, 899, 5, 1300, Objectives, steps, ok).Passed);             // backups too far apart by design
        Assert.False(new RegionalResult("eu", 10, 899, 5, 900, Objectives, steps, [new("x", false, "")]).Passed);   // a residency check failed
    }

    [Fact]
    public void The_backup_interval_is_within_the_stated_RPO() => Assert.True(ReleaseMgmt.Infrastructure.Backup.BackupOptions.DefaultInterval.TotalSeconds <= Objectives.RpoSeconds);
}

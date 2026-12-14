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
    public void The_report_states_headroom_the_split_and_that_extrapolation_is_not_measurement()
    {
        List<StepTiming> steps = [new("1. restore", 2, ""), new("2. copy", 1, ""), new("3. start", 7, ""), new("RPO drill: restore", 0.5, "")];
        var r = new RegionalResult("eu", 11, 899, 5, 900.05, Objectives, steps, [new("x", true, "")], new DrillScale(2 * 1048576L, 1 * 1048576L));
        Assert.Equal(Objectives.RtoSeconds - 11, r.RtoHeadroomSeconds, 6);
        Assert.Equal(Objectives.RpoSeconds - 900.05, r.RpoHeadroomSeconds, 6);          // taken against the worse of measured and by-design
        Assert.Equal(3, r.ScalingSeconds, 6); Assert.Equal(8, r.FixedSeconds, 6);
        Assert.Equal(8 + 3.0 / 3 * 1024, r.ProjectedRtoSeconds(1024)!.Value, 6);        // fixed part + scaling part at the seen rate
        var md = r.ToMarkdown();
        Assert.Contains("provisional", md); Assert.Contains("Headroom", md); Assert.Contains("straight-line extrapolation, not measured", md); Assert.Contains("Not measured here", md);
        Assert.Contains("| 10 GB |", md); Assert.Contains("NO", md);                      // at the seen rate 10 GB does not fit 1 800 s, and the report says so
        Assert.Null(new RegionalResult("eu", 11, 899, 5, 900, Objectives, steps, [new("x", true, "")]).ProjectedRtoSeconds(1024));   // no scale recorded: no projection, never a made-up one
    }

    [Fact]
    public void The_backup_interval_is_within_the_stated_RPO() => Assert.True(ReleaseMgmt.Infrastructure.Backup.BackupOptions.DefaultInterval.TotalSeconds <= Objectives.RpoSeconds);
}

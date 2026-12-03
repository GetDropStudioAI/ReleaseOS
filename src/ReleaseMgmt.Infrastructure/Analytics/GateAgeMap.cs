using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using ReleaseMgmt.Domain.Services;

namespace ReleaseMgmt.Infrastructure.Analytics;

/// <summary>
/// REOS-215: the business days each overdue gate is past its due day, for M34 and M35. A business-day count cannot be written in SQL (weekends and the workspace's holidays are skipped), so the
/// statements receive the answer as the JSON object <c>:gate_bd</c> ({gate id: days}). Counted as <see cref="BusinessDays.Between"/> counts: the business days after the due day up to and
/// including today (the display-zone day, as the Gate board's own overdue days are), and at least 1 once the due day has passed, so a gate due Friday and read on Saturday is overdue by 1,
/// not 0, and the buckets always add up to the Gate board's overdue rows. The same rows as the Gate board: open (not Certified or Waived), past the due day, release not archived.
/// </summary>
public sealed class GateAgeMap
{
    public async Task<string> JsonAsync(SqliteConnection conn, IReadOnlyList<string> workspaces, string localDay, CancellationToken ct = default)
    {
        var scope = JsonSerializer.Serialize(workspaces);
        var today = DateOnly.ParseExact(localDay, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        var holidays = new Dictionary<string, HashSet<DateOnly>>(StringComparer.Ordinal);
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT WorkspaceId, Day FROM Holidays WHERE WorkspaceId IN (SELECT value FROM json_each($ws))";
            cmd.Parameters.AddWithValue("$ws", scope);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                if (!holidays.TryGetValue(r.GetString(0), out var set)) holidays[r.GetString(0)] = set = [];
                set.Add(DateOnly.ParseExact(r.GetString(1), "yyyy-MM-dd", CultureInfo.InvariantCulture));
            }
        }
        var days = new SortedDictionary<string, int>(StringComparer.Ordinal);
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT g.Id, t.WorkspaceId, g.DueOn
                FROM StageGates g JOIN ReleaseTrains t ON t.Id = g.ReleaseTrainId
                WHERE t.WorkspaceId IN (SELECT value FROM json_each($ws)) AND t.ArchivedAt IS NULL AND g.Status NOT IN ('Certified', 'Waived') AND g.DueOn < $today
                """;
            cmd.Parameters.AddWithValue("$ws", scope);
            cmd.Parameters.AddWithValue("$today", localDay);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var due = DateOnly.ParseExact(r.GetString(2), "yyyy-MM-dd", CultureInfo.InvariantCulture);
                days[r.GetString(0)] = Math.Max(1, BusinessDays.Between(due, today, holidays.GetValueOrDefault(r.GetString(1)) ?? []));
            }
        }
        return JsonSerializer.Serialize(days);
    }
}

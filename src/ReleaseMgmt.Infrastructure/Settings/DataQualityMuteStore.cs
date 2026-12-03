using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace ReleaseMgmt.Infrastructure.Settings;

/// <summary>One muted finding: the finding's key (rule and row), why, who, and when the mute ends. Times are UTC ISO-8601 text. The reason and the person are also in the audit row.</summary>
public sealed class DataQualityMute
{
    public string Id { get; set; } = "";
    public string WorkspaceId { get; set; } = "";
    public string FindingKey { get; set; } = "";
    public string RuleKey { get; set; } = "";
    public string Reason { get; set; } = "";
    public string MutedByUserId { get; set; } = "";
    public string MutedAt { get; set; } = "";
    public string ExpiresAt { get; set; } = "";
}

/// <summary>The file's content: every mute of every workspace, ended ones included until they are pruned.</summary>
public sealed class DataQualityMutes
{
    public List<DataQualityMute> Mutes { get; set; } = [];
    public long Revision { get; set; }
}

/// <summary>
/// REOS-218 (no schema change, as the story asks): mutes of data-quality findings live in a small JSON file beside the database (<c>DataQuality:MutesPath</c>, default <c>data-quality-mutes.json</c>), written
/// atomically and read again whenever its timestamp or size changes, like <see cref="RuntimeSettingsStore"/>. A file that cannot be read is NOT "no mutes" in silence: the problem is kept in
/// <see cref="Problem"/>, logged, and shown on the screen, and the file is left alone until the next save. Nothing secret is stored. Each mute and each unmute also writes an audit row, in the service.
/// </summary>
public sealed class DataQualityMuteStore(string path, ILogger<DataQualityMuteStore>? log = null)
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly object _gate = new();
    private DataQualityMutes _current = new();
    private (DateTime Written, long Length)? _stamp;
    private string? _problem;

    public string Path { get; } = System.IO.Path.GetFullPath(path);

    public static string DefaultPath(string databaseDirectory) => System.IO.Path.Combine(databaseDirectory, "data-quality-mutes.json");

    /// <summary>A copy of the mutes.</summary>
    public List<DataQualityMute> All { get { lock (_gate) { Refresh(); return [.. _current.Mutes.Select(Copy)]; } } }

    /// <summary>Why the file could not be read, or null.</summary>
    public string? Problem { get { lock (_gate) { Refresh(); return _problem; } } }

    /// <summary>Applies <paramref name="change"/> to a copy of the mutes and writes the result. Returns the mutes as they were, so a caller can put them back when the audit row fails.</summary>
    public List<DataQualityMute> Update(Action<List<DataQualityMute>> change)
    {
        lock (_gate)
        {
            Refresh();
            if (_problem is not null) throw new IOException($"The mutes file cannot be read ({_problem}). Fix or remove {Path} before muting.");
            var before = _current.Mutes.Select(Copy).ToList();
            var next = _current.Mutes.Select(Copy).ToList();
            change(next);
            Write(new DataQualityMutes { Mutes = next, Revision = _current.Revision + 1 });
            return before;
        }
    }

    /// <summary>Puts a previous list back (the compensation when a save could not be audited).</summary>
    public void Restore(List<DataQualityMute> previous)
    {
        lock (_gate)
        {
            Refresh();
            Write(new DataQualityMutes { Mutes = [.. previous.Select(Copy)], Revision = _current.Revision + 1 });
        }
    }

    private static DataQualityMute Copy(DataQualityMute m) => new()
    {
        Id = m.Id, WorkspaceId = m.WorkspaceId, FindingKey = m.FindingKey, RuleKey = m.RuleKey, Reason = m.Reason, MutedByUserId = m.MutedByUserId, MutedAt = m.MutedAt, ExpiresAt = m.ExpiresAt,
    };

    private void Write(DataQualityMutes next)
    {
        var dir = System.IO.Path.GetDirectoryName(Path)!;
        Directory.CreateDirectory(dir);
        var tmp = Path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(next, Json));
        File.Move(tmp, Path, overwrite: true);
        _current = next;
        _problem = null;
        var info = new FileInfo(Path);
        _stamp = (info.LastWriteTimeUtc, info.Length);
    }

    private void Refresh()
    {
        var info = new FileInfo(Path);
        if (!info.Exists)
        {
            if (_stamp is not null || _problem is not null) { _current = new(); _stamp = null; _problem = null; }
            return;
        }
        if (_stamp == (info.LastWriteTimeUtc, info.Length)) return;
        try
        {
            _current = JsonSerializer.Deserialize<DataQualityMutes>(File.ReadAllText(Path), Json) ?? new();
            _problem = null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            _problem = ex.GetType().Name + ": " + ex.Message;
            log?.LogError(ex, "The data-quality mutes file {Path} cannot be read; no mute is applied until it is fixed", Path);
        }
        _stamp = (info.LastWriteTimeUtc, info.Length);
    }
}

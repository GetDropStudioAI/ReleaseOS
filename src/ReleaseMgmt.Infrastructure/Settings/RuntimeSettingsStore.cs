using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace ReleaseMgmt.Infrastructure.Settings;

/// <summary>
/// REOS-212: what an administrator sets from the app instead of a config file. Nothing here is a secret: the PDF licence tier is a legal choice, and the AI provider is a name. The AI key itself stays in the
/// Data Protection key store (rule 11); only WHEN and BY WHOM it was last changed is kept here. Users are stored as ids and shown by name.
/// </summary>
public sealed class RuntimeSettings
{
    /// <summary>Community, Professional or Enterprise; null = nobody has chosen. Never defaulted (DECISIONS OI-2).</summary>
    public string? PdfLicense { get; set; }
    public string? PdfLicenseConfirmedByUserId { get; set; }
    public string? PdfLicenseConfirmedAt { get; set; }
    /// <summary><c>anthropic</c> or <c>fake</c>; null = not chosen here (the default applies).</summary>
    public string? AiProvider { get; set; }
    public string? AiKeyChangedByUserId { get; set; }
    public string? AiKeyChangedAt { get; set; }
    /// <summary>Counts saves, so a reader can tell two snapshots apart.</summary>
    public long Revision { get; set; }
}

/// <summary>
/// REOS-212 (no schema change): the host settings file beside the database (<c>RuntimeSettings:Path</c>, default <c>runtime-settings.json</c> next to the database file; never in git, never under wwwroot). Written atomically
/// (temp file, then move), read again whenever its timestamp or size changes, so a save is seen by the next export without a restart. A file that cannot be read is NOT treated as "nothing set" in silence: the problem is
/// logged, kept in <see cref="Problem"/> and shown on the screen, and the file is left alone until an administrator saves again.
/// </summary>
public sealed class RuntimeSettingsStore(string path, ILogger<RuntimeSettingsStore>? log = null)
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };
    private readonly object _gate = new();
    private RuntimeSettings _current = new();
    private (DateTime Written, long Length)? _stamp;
    private string? _problem;

    public string Path { get; } = System.IO.Path.GetFullPath(path);

    /// <summary>A copy: callers cannot change the cached snapshot.</summary>
    public RuntimeSettings Current { get { lock (_gate) { Refresh(); return Copy(_current); } } }

    /// <summary>Why the file could not be read, or null.</summary>
    public string? Problem { get { lock (_gate) { Refresh(); return _problem; } } }

    public static string DefaultPath(string databaseDirectory) => System.IO.Path.Combine(databaseDirectory, "runtime-settings.json");

    /// <summary>Applies <paramref name="change"/> to a copy of the current settings and writes the result atomically. Returns the settings as they were before, so a caller can put them back.</summary>
    public RuntimeSettings Update(Action<RuntimeSettings> change)
    {
        lock (_gate)
        {
            Refresh();
            var before = Copy(_current);
            var next = Copy(_current);
            change(next);
            next.Revision = before.Revision + 1;
            Write(next);
            return before;
        }
    }

    /// <summary>Puts a snapshot back (the compensation when a save could not be audited). The revision keeps counting up.</summary>
    public void Restore(RuntimeSettings snapshot)
    {
        lock (_gate)
        {
            Refresh();
            var copy = Copy(snapshot);
            copy.Revision = _current.Revision + 1;
            Write(copy);
        }
    }

    private void Write(RuntimeSettings s)
    {
        var dir = System.IO.Path.GetDirectoryName(Path)!;
        Directory.CreateDirectory(dir);
        var tmp = Path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(s, Json));
        if (!OperatingSystem.IsWindows())
        {
            try { File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException) { /* best effort: nothing in the file is a secret */ }
        }
        File.Move(tmp, Path, overwrite: true);
        _current = s; _problem = null; _stamp = Stamp();
    }

    private (DateTime, long)? Stamp() => File.Exists(Path) ? (File.GetLastWriteTimeUtc(Path), new FileInfo(Path).Length) : null;

    private void Refresh()
    {
        var stamp = Stamp();
        if (stamp == _stamp && (_stamp is not null || _problem is null)) return;
        _stamp = stamp;
        if (stamp is null) { _current = new RuntimeSettings(); _problem = null; return; }
        try
        {
            _current = JsonSerializer.Deserialize<RuntimeSettings>(File.ReadAllText(Path), Json) ?? new RuntimeSettings();
            _problem = null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // Fail fast, never silent: nothing is applied from a file we cannot read, the screen says so, and the log carries it (the message names the file, never a value).
            _current = new RuntimeSettings();
            _problem = $"The runtime settings file {Path} could not be read ({ex.GetType().Name}). Nothing from it is applied. Saving a setting here writes a new file; or repair or remove the file.";
            log?.LogError("{Problem}", _problem);
        }
    }

    private static RuntimeSettings Copy(RuntimeSettings s) => new()
    {
        PdfLicense = s.PdfLicense, PdfLicenseConfirmedByUserId = s.PdfLicenseConfirmedByUserId, PdfLicenseConfirmedAt = s.PdfLicenseConfirmedAt,
        AiProvider = s.AiProvider, AiKeyChangedByUserId = s.AiKeyChangedByUserId, AiKeyChangedAt = s.AiKeyChangedAt, Revision = s.Revision,
    };
}

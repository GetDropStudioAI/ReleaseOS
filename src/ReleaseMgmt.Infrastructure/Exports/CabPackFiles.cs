using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ReleaseMgmt.Domain.Services;

namespace ReleaseMgmt.Infrastructure.Exports;

/// <summary>
/// REOS-181: the files the evidence pack carries for the change requests linked to its train: <c>cab/CHG-0001.json</c> per change, holding the request and every decision on it. The bytes are deterministic (fixed
/// property order, ISO-8601 UTC instants, no clock), so the SHA-256 in manifest.csv and in the PDF is the hash of exactly what is in the ZIP and the same data always hashes the same.
/// </summary>
public static class CabPackFiles
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static string? Iso(DateTime? t) => t is { } v ? DateTime.SpecifyKind(v, DateTimeKind.Utc).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture) : null;

    public static IReadOnlyList<CabPackFile> Build(IReadOnlyList<CabPackChange> changes)
    {
        var files = new List<CabPackFile>();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in changes)
        {
            var stem = ExportSupport.SafeFileStem(c.Key, 40);
            var path = $"cab/{stem}.json";
            for (var n = 2; !used.Add(path); n++) path = $"cab/{stem}-{n}.json";   // two keys that differ only in characters the file name cannot hold
            var doc = new
            {
                changeKey = c.Key, id = c.Id, title = c.Title, changeType = c.ChangeType, status = c.Status, riskLevel = c.Risk, requestedBy = c.RequestedBy,
                createdAt = Iso(c.CreatedAt), submittedAt = Iso(c.SubmittedAt), decidedAt = Iso(c.DecidedAt), implementedAt = Iso(c.ImplementedAt), closedAt = Iso(c.ClosedAt),
                plannedStartAt = Iso(c.PlannedStart), plannedEndAt = Iso(c.PlannedEnd), rollbackNote = c.RollbackNote,
                decisions = c.Decisions.Select(d => new { decision = d.Decision, decidedBy = d.By, decidedAt = Iso(d.At), retroactive = d.Retroactive, meeting = d.Meeting, rationale = d.Rationale }),
            };
            var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(doc, Options) + "\n");
            files.Add(new CabPackFile(path, c.Key, bytes, Convert.ToHexStringLower(SHA256.HashData(bytes))));
        }
        return files;
    }
}

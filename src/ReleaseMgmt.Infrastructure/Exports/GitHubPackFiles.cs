using System.Security.Cryptography;
using System.Text;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Domain.Sync;
using ReleaseMgmt.Infrastructure.GitHub;

namespace ReleaseMgmt.Infrastructure.Exports;

/// <summary>
/// REOS-170: the file the evidence pack carries for each GitHub release manifest: <c>github/{repository}.csv</c>, one row per merged pull request between the two tags. Deterministic bytes (no clock, a fixed order, CSV-injection
/// safe), so the SHA-256 in manifest.csv and in the PDF is the hash of exactly what is in the ZIP.
/// </summary>
public static class GitHubPackFiles
{
    public static IReadOnlyList<GitHubPackFile> Build(IReadOnlyList<GitHubManifestView> manifests)
    {
        var files = new List<GitHubPackFile>();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in manifests)
        {
            var stem = ExportSupport.SafeFileStem(m.Repository.Replace('/', '-'), 60);
            var path = $"github/{stem}.csv";
            for (var n = 2; !used.Add(path); n++) path = $"github/{stem}-{n}.csv";
            var bytes = new UTF8Encoding(false).GetBytes(GitHubManifestRules.Csv(m.Repository, m.FromTag, m.ToTag, m.Items.Select(i => new GitHubManifestLine(i.Number, i.Title, i.Author, i.MergedAt, i.MergeCommitSha))));
            files.Add(new GitHubPackFile(path, m.Repository, bytes, Convert.ToHexStringLower(SHA256.HashData(bytes))));
        }
        return files;
    }
}

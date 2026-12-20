using System.Diagnostics;
using System.Globalization;
using Npgsql;

namespace ReleaseMgmt.Infrastructure.Backup;

/// <summary>
/// REOS-230 (Q-230b): the built-in backup on Postgres. <c>pg_dump --format=custom</c> of the whole database into the same directory, with the same names, the same cadence and the same retention as the SQLite
/// copy (15-minute files kept 2 days, one nightly per UTC day kept 30), and the same rule: a file that does not pass its check is deleted and the backup fails (the loop and the queue raise the
/// <c>Backup/BackupFailed</c> alert). The check is <c>pg_restore --list</c>, which reads the archive's table of contents and fails on a truncated or corrupt file. A dump is logical and consistent (one snapshot) but is NOT
/// point-in-time recovery: a deployment that needs PITR still runs the database service's WAL archiving, and this file is the portable, restorable-anywhere copy that does not depend on it.
/// The binaries come from <c>Backup:Postgres:PgDump</c> / <c>Backup:Postgres:PgRestore</c> (default: on the PATH). A missing binary is a failed backup with that reason, never a skipped one.
/// The password goes to the child through PGPASSWORD, never on its command line (CLAUDE.md rule 11).
/// </summary>
public static class PgBackupRunner
{
    public const string Extension = ".dump";
    public static readonly TimeSpan Timeout = TimeSpan.FromMinutes(10);

    public sealed record Tools(string PgDump = "pg_dump", string PgRestore = "pg_restore");

    public static string Backup(string connectionString, string backupDir, DateTime utcNow, Tools tools, bool nightly = false)
    {
        Directory.CreateDirectory(backupDir);
        var file = Path.Combine(backupDir, $"{(nightly ? BackupRunner.NightlyPrefix : BackupRunner.Prefix)}{utcNow.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture)}{Extension}");
        var b = new NpgsqlConnectionStringBuilder(connectionString);
        Run(tools.PgDump, ["--format=custom", "--no-owner", "--no-privileges", $"--file={file}", .. Target(b)], b);
        try { Run(tools.PgRestore, ["--list", file], b, discardOutput: true); }
        catch (Exception ex)
        {
            File.Delete(file);
            throw new InvalidOperationException($"Backup failed its check (pg_restore --list): {ex.Message}", ex);
        }
        return file;
    }

    /// <summary>Restores a dump into the (empty) database the connection string names. The database must exist; the dump's tables must not.</summary>
    public static void Restore(string backupFile, string connectionString, Tools tools)
    {
        var b = new NpgsqlConnectionStringBuilder(connectionString);
        Run(tools.PgRestore, ["--list", backupFile], b, discardOutput: true);   // refuse an unhealthy backup before touching the target
        Run(tools.PgRestore, ["--no-owner", "--no-privileges", "--exit-on-error", $"--dbname={b.Database}", .. HostArgs(b), backupFile], b);
    }

    private static IEnumerable<string> HostArgs(NpgsqlConnectionStringBuilder b) =>
        [$"--host={b.Host}", $"--port={b.Port}", $"--username={b.Username}", "--no-password"];

    private static IEnumerable<string> Target(NpgsqlConnectionStringBuilder b) => [.. HostArgs(b), $"--dbname={b.Database}"];

    private static void Run(string exe, IEnumerable<string> args, NpgsqlConnectionStringBuilder b, bool discardOutput = false)
    {
        var psi = new ProcessStartInfo(exe) { RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        if (!string.IsNullOrEmpty(b.Password)) psi.Environment["PGPASSWORD"] = b.Password;
        psi.Environment["PGSSLMODE"] = b.SslMode switch { SslMode.Disable => "disable", SslMode.Require => "require", SslMode.VerifyCA => "verify-ca", SslMode.VerifyFull => "verify-full", _ => "prefer" };
        Process p;
        try { p = Process.Start(psi) ?? throw new InvalidOperationException($"Could not start {exe}"); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            throw new InvalidOperationException($"The Postgres backup needs {exe} (Backup:Postgres:PgDump / PgRestore name its path): {ex.Message}", ex);
        }
        using (p)
        {
            var err = p.StandardError.ReadToEndAsync();
            var outp = discardOutput ? Task.Run(() => { p.StandardOutput.BaseStream.CopyTo(Stream.Null); }) : p.StandardOutput.ReadToEndAsync();
            if (!p.WaitForExit(Timeout))
            {
                try { p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { /* it ended between the timeout and the kill */ }
                throw new TimeoutException($"{Path.GetFileName(exe)} did not finish within {Timeout.TotalMinutes:0} minutes");
            }
            outp.Wait(); err.Wait();
            if (p.ExitCode != 0) throw new InvalidOperationException($"{Path.GetFileName(exe)} exited with {p.ExitCode}: {err.Result.Trim()}");
        }
    }
}

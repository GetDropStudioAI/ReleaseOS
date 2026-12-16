using Microsoft.Extensions.DependencyInjection.Extensions;
using ReleaseMgmt.Infrastructure.JobQueue;

namespace ReleaseMgmt.Api.Jobs;

/// <summary>
/// REOS-201 (finish C): a job type that exists ONLY so the multi-process load run (docs/LOAD_TEST.md, section 6; tests/ReleaseMgmt.DrDrill.Tests/MultiProcessJobQueueTests.cs) can observe what the queue really did across several OS
/// processes. Registered only when <c>Jobs:LoadProbe:LogPath</c> is set (default: unset, so no production host has the type and it would leave such a job untouched). Each run appends one line when it starts and one when it ends to that
/// path with this process's id added (<c>&lt;LogPath&gt;.&lt;pid&gt;</c>: one file per process, because .NET's FileMode.Append is not O_APPEND on Linux and two processes appending to one file overwrite each other's lines): <c>S|E &lt;jobId&gt; &lt;attempt&gt; &lt;workerId&gt;</c>. It holds the job for <c>holdMs</c> from its payload (default 0) so a test can kill the process while it holds a lease.
/// No schema, no side effect on the database: the queue's own rows say the rest.
/// </summary>
public static class LoadProbeRegistration
{
    public const string JobType = "loadtest.probe";

    public static IServiceCollection AddJobLoadProbe(this IServiceCollection services, IConfiguration config)
    {
        var path = config["Jobs:LoadProbe:LogPath"];
        if (string.IsNullOrWhiteSpace(path)) return services;
        services.AddSingleton<IJobHandler>(sp => new LoadProbeHandler(path, sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<JobWorkerIdentity>()));
        return services;
    }
}

public sealed class LoadProbeHandler(string logPath, TimeProvider time, JobWorkerIdentity worker) : IJobHandler
{
    public string Type => LoadProbeRegistration.JobType;

    public async Task RunAsync(JobContext job, CancellationToken ct)
    {
        Append($"S {job.Id} {job.Attempt} {worker.Id}");
        var hold = job.Payload.ValueKind == System.Text.Json.JsonValueKind.Object && job.Payload.TryGetProperty("holdMs", out var h) && h.TryGetInt32(out var ms) ? Math.Clamp(ms, 0, 60_000) : 0;
        if (hold > 0) await Task.Delay(TimeSpan.FromMilliseconds(hold), time, ct);
        Append($"E {job.Id} {job.Attempt} {worker.Id}");
    }

    private readonly object _gate = new();   // handlers of one process run concurrently, and FileMode.Append is not atomic

    private void Append(string line)
    {
        lock (_gate)
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(line + "\n");
            using var fs = new FileStream(logPath + "." + Environment.ProcessId, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            fs.Write(bytes, 0, bytes.Length);
        }
    }
}

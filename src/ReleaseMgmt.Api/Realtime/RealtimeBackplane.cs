using System.Collections.Concurrent;

namespace ReleaseMgmt.Api.Realtime;

/// <summary>
/// REOS-201: one live push as it crosses between hosts. <see cref="Origin"/> is the host that made it (it has already delivered to its own connections, so it ignores its own envelopes); <see cref="Group"/> is the SignalR group
/// the push belongs to (<see cref="TrainsHub.WorkspaceGroup"/> or <see cref="TrainsHub.MemberGroup"/>), or null for "everyone" (a host-wide alert). A tenant or workspace therefore never leaks: a receiving host sends only to the
/// named group's connections. The arguments travel as JSON text; the hint carries ids, never a secret or customer text (D7: clients refetch, they do not trust payloads).
/// </summary>
public sealed record RealtimeEnvelope(string Id, string Origin, string? Group, string Method, string ArgsJson);

/// <summary>
/// REOS-201 (the SignalR backplane seam): how a push made on one host reaches the clients connected to another. With several hosts a push made by one reaches only that host's connections; a backplane carries it to the rest.
/// The default, <see cref="InProcessRealtimeBackplane"/>, is the single-process mode: nothing leaves the process, as today. A shared channel (Redis pub/sub, or the Postgres edition's LISTEN/NOTIFY) is a second implementation of
/// this interface; neither is built (no hosted dependency yet), and <c>Realtime:Backplane</c> naming one stops the start (docs/JOB_QUEUE.md, "SignalR backplane"). The seam is NOT yet wired into <see cref="SignalRPublisher"/>:
/// wiring it changes every push, so it waits for a real second implementation to prove against.
/// </summary>
public interface IRealtimeBackplane
{
    /// <summary>The name in <c>Realtime:Backplane</c>.</summary>
    string Name { get; }
    /// <summary>Hands a push this host has already delivered locally to the other hosts. Must not deliver it back to the caller's own subscription.</summary>
    Task PublishAsync(RealtimeEnvelope envelope, CancellationToken ct = default);
    /// <summary>Receives pushes made by OTHER hosts (never this host's own). Dispose to stop.</summary>
    IDisposable Subscribe(string hostId, Func<RealtimeEnvelope, Task> deliver);
}

/// <summary>
/// The single-process default: there is no other host, so publishing does nothing and a subscription never fires. <see cref="Linked"/> returns a bus several instances SHARE, which is how tests (and a developer running two hosts in
/// one process) stand in for a real channel: each subscriber gets every envelope except its own host's.
/// </summary>
public sealed class InProcessRealtimeBackplane : IRealtimeBackplane
{
    private readonly ConcurrentDictionary<Guid, (string Host, Func<RealtimeEnvelope, Task> Deliver)>? _shared;
    private InProcessRealtimeBackplane(ConcurrentDictionary<Guid, (string, Func<RealtimeEnvelope, Task>)>? shared) => _shared = shared;

    public InProcessRealtimeBackplane() : this(null) { }
    public static InProcessRealtimeBackplane Linked() => new(new());
    public string Name => "InProcess";

    public async Task PublishAsync(RealtimeEnvelope envelope, CancellationToken ct = default)
    {
        if (_shared is null) return;
        foreach (var (_, sub) in _shared.ToArray())
            if (sub.Host != envelope.Origin) await sub.Deliver(envelope);
    }

    public IDisposable Subscribe(string hostId, Func<RealtimeEnvelope, Task> deliver)
    {
        if (_shared is null) return NoSubscription.Instance;
        var id = Guid.NewGuid();
        _shared[id] = (hostId, deliver);
        return new Subscription(() => _shared.TryRemove(id, out _));
    }

    private sealed class Subscription(Action stop) : IDisposable { public void Dispose() => stop(); }
    private sealed class NoSubscription : IDisposable { public static readonly NoSubscription Instance = new(); public void Dispose() { } }

    /// <summary>The configured backplane. Only <c>InProcess</c> exists; anything else is refused at start naming the key, never quietly replaced (rule 8).</summary>
    public static IRealtimeBackplane From(IConfiguration config)
    {
        var name = config["Realtime:Backplane"];
        if (string.IsNullOrWhiteSpace(name) || name.Equals("InProcess", StringComparison.OrdinalIgnoreCase)) return new InProcessRealtimeBackplane();
        throw new InvalidOperationException($"Realtime:Backplane '{name}' is not available: only InProcess is built (Redis and Postgres LISTEN/NOTIFY are documented in docs/JOB_QUEUE.md, not implemented)");
    }
}

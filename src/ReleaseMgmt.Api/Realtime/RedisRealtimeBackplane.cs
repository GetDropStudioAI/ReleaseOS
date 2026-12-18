using System.Text.Json;
using Microsoft.AspNetCore.SignalR;
using ReleaseMgmt.Domain.Common;
using StackExchange.Redis;

namespace ReleaseMgmt.Api.Realtime;

/// <summary>
/// REOS-201 (finish C): the Redis implementation of <see cref="IRealtimeBackplane"/> (<c>Realtime:Backplane=Redis</c>). One pub/sub channel (<c>Realtime:Redis:Channel</c>, default <c>releaseos:realtime</c>); a host publishes the
/// envelope of a push it has already delivered to its own connections, and every other host's subscription drops envelopes with its own origin, checks the envelope, and sends to the named SignalR group only. Redis pub/sub is
/// fire-and-forget: a host that is disconnected from Redis misses the pushes made meanwhile. That is acceptable because every push is a hint (D7: clients refetch through the API, and reconnect refetches), and it is stated in docs/JOB_QUEUE.md.
/// Nothing but ids travels (RealtimeEnvelope), and the channel is a trust boundary: <see cref="RealtimeEnvelopeGuard"/> rejects an envelope that names a group outside the workspace namespace or a method the hub does not send.
/// </summary>
public sealed class RedisRealtimeBackplane : IRealtimeBackplane, IDisposable
{
    private readonly IConnectionMultiplexer _mux;
    private readonly RedisChannel _channel;
    private readonly ILogger _log;
    private readonly IAlertSink? _alerts;
    private readonly bool _ownsConnection;

    public RedisRealtimeBackplane(IConnectionMultiplexer mux, string channel, ILogger log, IAlertSink? alerts = null, bool ownsConnection = false)
    {
        _mux = mux; _channel = RedisChannel.Literal(channel); _log = log; _alerts = alerts; _ownsConnection = ownsConnection;
    }

    public string Name => "Redis";

    public async Task PublishAsync(RealtimeEnvelope envelope, CancellationToken ct = default) =>
        await _mux.GetSubscriber().PublishAsync(_channel, JsonSerializer.Serialize(envelope)).WaitAsync(ct);

    public IDisposable Subscribe(string hostId, Func<RealtimeEnvelope, Task> deliver)
    {
        var sub = _mux.GetSubscriber();
        void Handler(RedisChannel ch, RedisValue value) => _ = HandleAsync(hostId, value, deliver);
        sub.Subscribe(_channel, Handler);
        return new Unsubscribe(() => sub.Unsubscribe(_channel, Handler));
    }

    private async Task HandleAsync(string hostId, RedisValue value, Func<RealtimeEnvelope, Task> deliver)
    {
        try
        {
            RealtimeEnvelope? env;
            try { env = JsonSerializer.Deserialize<RealtimeEnvelope>((string?)value ?? ""); }
            catch (JsonException ex) { await RejectAsync("is not valid JSON: " + ex.Message); return; }
            if (env is null) { await RejectAsync("is empty"); return; }
            if (env.Origin == hostId) return;   // this host already delivered it locally
            if (RealtimeEnvelopeGuard.Check(env) is { } problem) { await RejectAsync(problem); return; }
            await deliver(env);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Realtime backplane delivery failed");
            await RaiseAsync("DeliveryFailed", "Live updates from another host could not be delivered here: " + ex.Message);
        }
    }

    private async Task RejectAsync(string why)
    {
        _log.LogWarning("Realtime backplane rejected an envelope: {Why}", why);
        await RaiseAsync("EnvelopeRejected", "A live-update message on the Redis channel was rejected: " + why);
    }

    private async Task RaiseAsync(string kind, string message)
    {
        if (_alerts is null) return;
        try { await _alerts.RaiseAsync("Realtime", kind, "backplane", message); }
        catch (Exception ex) { _log.LogError(ex, "Could not raise the realtime backplane alert"); }
    }

    public void Dispose() { if (_ownsConnection) _mux.Dispose(); }

    private sealed class Unsubscribe(Action stop) : IDisposable { public void Dispose() => stop(); }
}

/// <summary>What a receiving host accepts from the shared channel. A group is the workspace group or a member group inside it (<c>ws:&lt;id&gt;</c>, <c>ws:&lt;id&gt;:u:&lt;user&gt;</c>) or null for everyone (the host-wide alert); the method is one the hub itself sends.</summary>
public static class RealtimeEnvelopeGuard
{
    /// <summary>The only method that may go to everyone: a host-wide alert (a workspace-less sync alert). Every tenant-scoped hint must name its group.</summary>
    private static readonly HashSet<string> HostWide = new(StringComparer.Ordinal) { TrainsHub.SyncAlertRaised };

    /// <summary>The module event names are an open set (an add-on module's own events), so a group-scoped push may carry any simple identifier; a push to everyone (no group) may only be the host-wide alert, so a forged tenant hint can never be broadcast.</summary>
    public static string? Check(RealtimeEnvelope e)
    {
        if (string.IsNullOrWhiteSpace(e.Method) || e.Method.Length > 64 || !e.Method.All(c => char.IsLetterOrDigit(c) || c == '_' || c == '.')) return "has an invalid method name";
        if (e.Group is null) return HostWide.Contains(e.Method) ? null : $"sends '{e.Method}' to everyone";
        if (e.Group.Length is 0 or > 200 || !e.Group.StartsWith("ws:", StringComparison.Ordinal) || e.Group.Length == 3) return "names a group outside the workspace namespace";
        try { using var d = JsonDocument.Parse(e.ArgsJson); if (d.RootElement.ValueKind != JsonValueKind.Array) return "has arguments that are not a list"; }
        catch (JsonException) { return "has arguments that are not JSON"; }
        return null;
    }
}

public static class RealtimeBackplanes
{
    public const string RedisChannelDefault = "releaseos:realtime";

    /// <summary>
    /// The configured backplane (<c>Realtime:Backplane</c>): <c>InProcess</c> (default) or <c>Redis</c>, which needs <c>Realtime:Redis:ConnectionString</c> (a secret: set it by environment variable or the OS secret store, never in a committed
    /// appsettings, rule 11). Redis that cannot be reached at start stops the start (rule 8); once connected the client reconnects by itself, and a failed publish is logged and raised as an alert by <see cref="RealtimeFanout"/>.
    /// Anything else stops the start naming the key.
    /// </summary>
    public static IRealtimeBackplane From(IConfiguration config, ILoggerFactory logs, IAlertSink? alerts = null)
    {
        var name = config["Realtime:Backplane"];
        if (string.IsNullOrWhiteSpace(name) || name.Equals("InProcess", StringComparison.OrdinalIgnoreCase)) return new InProcessRealtimeBackplane();
        if (!name.Equals("Redis", StringComparison.OrdinalIgnoreCase)) return InProcessRealtimeBackplane.From(config);   // throws, naming the key
        var cs = config["Realtime:Redis:ConnectionString"];
        if (string.IsNullOrWhiteSpace(cs)) throw new InvalidOperationException("Realtime:Backplane is Redis but Realtime:Redis:ConnectionString is not set (set it by environment variable or the OS secret store, not in a committed file)");
        var channel = config["Realtime:Redis:Channel"];
        if (string.IsNullOrWhiteSpace(channel)) channel = RedisChannelDefault;
        var seconds = config.GetValue("Realtime:Redis:ConnectTimeoutSeconds", 5);
        if (seconds is < 1 or > 120) throw new InvalidOperationException("Realtime:Redis:ConnectTimeoutSeconds must be a whole number from 1 to 120");
        ConfigurationOptions opts;
        try { opts = ConfigurationOptions.Parse(cs); }
        catch (ArgumentException ex) { throw new InvalidOperationException("Realtime:Redis:ConnectionString is not a valid Redis connection string: " + ex.Message); }
        opts.AbortOnConnectFail = true;   // the first connection must work; afterwards StackExchange.Redis reconnects on its own
        opts.ConnectTimeout = seconds * 1000;
        opts.ClientName = "releaseos-realtime";
        IConnectionMultiplexer mux;
        try { mux = ConnectionMultiplexer.Connect(opts); }
        catch (RedisConnectionException ex) { throw new InvalidOperationException("Realtime:Backplane is Redis but Redis cannot be reached: " + ex.Message, ex); }
        return new RedisRealtimeBackplane(mux, channel, logs.CreateLogger<RedisRealtimeBackplane>(), alerts, ownsConnection: true);
    }
}

/// <summary>
/// REOS-201: every live push goes through here: delivered to this host's own connections first (as before), then handed to the backplane for the other hosts. A backplane failure never fails the caller's change (a push is a hint):
/// it is logged and raised once as an alert (<c>Realtime/BackplaneFailed</c>) until a publish succeeds again, so a Redis outage is visible and does not flood. Also used by the hub for CAB presence.
/// </summary>
public sealed class RealtimeFanout(IHubContext<TrainsHub> hub, IRealtimeBackplane backplane, IServiceProvider services, ILogger<RealtimeFanout> log)
{
    private int _failing;

    /// <summary>This host's identity on the backplane: its own envelopes are not delivered back to it.</summary>
    public string HostId { get; } = Guid.NewGuid().ToString("N");

    /// <summary>Sends to one group (workspace or member), or to everyone when <paramref name="group"/> is null.</summary>
    public async Task SendAsync(string? group, string method, object?[] args, CancellationToken ct = default)
    {
        await (group is null ? hub.Clients.All : hub.Clients.Group(group)).SendCoreAsync(method, args, ct);
        try
        {
            await backplane.PublishAsync(new RealtimeEnvelope(Guid.NewGuid().ToString("N"), HostId, group, method, JsonSerializer.Serialize(args)), ct);
            Interlocked.Exchange(ref _failing, 0);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogError(ex, "Realtime backplane publish failed ({Method} to {Group})", method, group ?? "everyone");
            if (Interlocked.Exchange(ref _failing, 1) == 0)   // once per outage: the alert itself is pushed through here
                try { await services.GetRequiredService<IAlertSink>().RaiseAsync("Realtime", "BackplaneFailed", "backplane", $"Live updates are not reaching clients on other hosts ({backplane.Name}): {ex.Message}", ct); }
                catch (Exception ax) { log.LogError(ax, "Could not raise the realtime backplane alert"); }
        }
    }

    /// <summary>Delivers an envelope that another host published to this host's own connections.</summary>
    public async Task DeliverRemoteAsync(RealtimeEnvelope e)
    {
        var args = JsonSerializer.Deserialize<JsonElement[]>(e.ArgsJson) ?? [];
        await (e.Group is null ? hub.Clients.All : hub.Clients.Group(e.Group)).SendCoreAsync(e.Method, args.Cast<object?>().ToArray());
    }
}

/// <summary>Starts the backplane when the host starts (so a bad <c>Realtime:Backplane</c> or an unreachable Redis stops the start, not the first push) and relays other hosts' pushes to this host's connections.</summary>
public sealed class RealtimeBackplaneRelay(IRealtimeBackplane backplane, RealtimeFanout fanout) : IHostedService
{
    private IDisposable? _sub;
    public Task StartAsync(CancellationToken ct) { _sub = backplane.Subscribe(fanout.HostId, fanout.DeliverRemoteAsync); return Task.CompletedTask; }
    public Task StopAsync(CancellationToken ct) { _sub?.Dispose(); return Task.CompletedTask; }
}

using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Threading.Channels;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using ReleaseMgmt.Api.Realtime;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Services;
using StackExchange.Redis;
using static ReleaseMgmt.Api.Tests.LifecycleContractTests;

namespace ReleaseMgmt.Api.Tests;

/// <summary>
/// A real Redis for the backplane tests. <c>REOS_TEST_REDIS</c> (a StackExchange.Redis connection string) names one; otherwise a <c>redis-server</c> found on PATH is started on a free loopback port (no persistence) and stopped when the test
/// process exits; with neither the Redis tests are SKIPPED with the reason below, never passed. No fake stands in for Redis here: the cross-host tests exercise the real pub/sub.
/// </summary>
public static class RedisTestServer
{
    private static readonly Lazy<(string? ConnectionString, string? SkipReason)> Server = new(Start);
    public static string? ConnectionString => Server.Value.ConnectionString;
    public static string? SkipReason => Server.Value.SkipReason;

    private static (string?, string?) Start()
    {
        var given = Environment.GetEnvironmentVariable("REOS_TEST_REDIS");
        if (!string.IsNullOrWhiteSpace(given))
        {
            try { using var m = ConnectionMultiplexer.Connect(given + ",connectTimeout=3000,abortConnect=true"); return (given, null); }
            catch (Exception ex) { return (null, $"REOS_TEST_REDIS={given} is not reachable ({ex.Message})"); }
        }
        var l = new TcpListener(IPAddress.Loopback, 0); l.Start(); var port = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop();
        try
        {
            var psi = new ProcessStartInfo("redis-server", ["--port", port.ToString(), "--bind", "127.0.0.1", "--save", "", "--appendonly", "no"]) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            var p = Process.Start(psi)!;
            p.BeginOutputReadLine(); p.BeginErrorReadLine();
            AppDomain.CurrentDomain.ProcessExit += (_, _) => { try { if (!p.HasExited) p.Kill(); } catch { /* exiting */ } };
            for (var i = 0; i < 50; i++)
            {
                try { using var m = ConnectionMultiplexer.Connect($"127.0.0.1:{port},connectTimeout=500,abortConnect=true"); return ($"127.0.0.1:{port}", null); }
                catch (RedisConnectionException) { Thread.Sleep(100); }
            }
            try { p.Kill(); } catch { /* gone */ }
            return (null, "redis-server was started but did not accept connections");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException)
        {
            return (null, "no Redis available: REOS_TEST_REDIS is not set and redis-server is not on PATH (" + ex.Message + ")");
        }
    }
}

/// <summary>A fact that is skipped, with the reason, when no Redis can be reached (<see cref="RedisTestServer"/>).</summary>
public sealed class RedisFactAttribute : FactAttribute
{
    public RedisFactAttribute() { if (RedisTestServer.SkipReason is { } why) Skip = why; }
}

/// <summary>
/// REOS-201 (finish C): the Redis backplane behind <see cref="SignalRPublisher"/>. Two real API hosts (each its own database, as two instances would have) share one real Redis channel; a push made on one reaches the clients
/// connected to the other, exactly once, and only the clients of the workspace it belongs to.
/// </summary>
public class RedisBackplaneTests
{
    private static ApiFactory Host(string channel, string connectionString) => new(settings: new Dictionary<string, string>
    {
        ["Realtime:Backplane"] = "Redis", ["Realtime:Redis:ConnectionString"] = connectionString, ["Realtime:Redis:Channel"] = channel,
    });

    /// <summary>A signed-in client of <paramref name="f"/> in workspace <paramref name="workspace"/> (null = the default one) that records every push.</summary>
    private static async Task<(HubConnection Hub, Channel<string> Events)> Listen(ApiFactory f, string email, string? workspace)
    {
        var login = await f.CreateClient().PostAsJsonAsync("/auth/dev-login", new { email, name = email.Split('@')[0], role = Roles.RTE });
        login.EnsureSuccessStatusCode();
        var cookie = login.Headers.GetValues("Set-Cookie").First().Split(';')[0];
        if (workspace is not null)
        {
            var id = UserId(f, email);
            Sql(f, $@"INSERT OR IGNORE INTO Workspaces(Id,Name,Slug,CreatedAt) VALUES('{workspace}','{workspace}','{workspace}','2026-10-01T00:00:00Z');
                      INSERT OR IGNORE INTO WorkspaceMembers(WorkspaceId,UserId,Role,AddedAt) VALUES('{workspace}','{id}','RTE','2026-10-01T00:00:00Z');
                      DELETE FROM WorkspaceMembers WHERE WorkspaceId='default' AND UserId='{id}';");
        }
        var events = Channel.CreateUnbounded<string>();
        var hub = new HubConnectionBuilder()
            .WithUrl(new Uri(f.Server.BaseAddress, "/hub/trains" + (workspace is null ? "" : "?workspace=" + workspace)), o =>
            {
                o.HttpMessageHandlerFactory = _ => f.Server.CreateHandler();
                o.Transports = HttpTransportType.LongPolling;
                o.Headers["Cookie"] = cookie;
            }).Build();
        hub.On<string, int>("TrainChanged", (id, v) => events.Writer.TryWrite($"TrainChanged {id} {v}"));
        hub.On<string>("NotificationCreated", id => events.Writer.TryWrite("NotificationCreated " + id));
        hub.On<string>("SyncAlertRaised", id => events.Writer.TryWrite("SyncAlertRaised " + id));
        await hub.StartAsync();
        return (hub, events);
    }

    private static async Task<List<string>> Drain(Channel<string> ch, TimeSpan window)
    {
        var seen = new List<string>();
        using var cts = new CancellationTokenSource(window);
        try { while (await ch.Reader.WaitToReadAsync(cts.Token)) while (ch.Reader.TryRead(out var e)) seen.Add(e); }
        catch (OperationCanceledException) { }
        return seen;
    }

    [RedisFact]
    public async Task A_push_on_one_host_reaches_clients_on_the_other_host_once_and_only_in_its_own_workspace()
    {
        var channel = "test:" + Guid.NewGuid().ToString("N");
        using var h1 = Host(channel, RedisTestServer.ConnectionString!);
        using var h2 = Host(channel, RedisTestServer.ConnectionString!);
        var (a1, e1) = await Listen(h1, "a1@alpha.test", null);        // default workspace, host 1
        var (a2, e2) = await Listen(h2, "a2@alpha.test", null);        // default workspace, host 2
        var (b2, eb2) = await Listen(h2, "b2@beta.test", "w-beta");    // another workspace, host 2
        var (b1, eb1) = await Listen(h1, "b1@beta.test", "w-beta");    // and on host 1
        await using (a1) await using (a2) await using (b1) await using (b2)
        {
            var publisher = h1.Services.GetRequiredService<IRealtimePublisher>();
            await publisher.TrainChangedAsync(WorkspaceIds.Default, "t-alpha", 7);

            Assert.Equal(["TrainChanged t-alpha 7"], await Drain(e2, TimeSpan.FromSeconds(3)));   // the other host's client hears it
            Assert.Equal(["TrainChanged t-alpha 7"], await Drain(e1, TimeSpan.FromSeconds(1)));   // this host's own client hears it once, not twice (no echo)
            Assert.Empty(await Drain(eb1, TimeSpan.FromSeconds(1)));                               // another tenant on either host hears nothing
            Assert.Empty(await Drain(eb2, TimeSpan.FromSeconds(1)));

            await h2.Services.GetRequiredService<IRealtimePublisher>().TrainChangedAsync("w-beta", "t-beta", 2);   // and the other way round
            Assert.Equal(["TrainChanged t-beta 2"], await Drain(eb1, TimeSpan.FromSeconds(3)));
            Assert.Equal(["TrainChanged t-beta 2"], await Drain(eb2, TimeSpan.FromSeconds(1)));
            Assert.Empty(await Drain(e1, TimeSpan.FromSeconds(1)));
            Assert.Empty(await Drain(e2, TimeSpan.FromSeconds(1)));
        }
    }

    [RedisFact]
    public async Task A_notification_reaches_only_its_user_on_the_other_host()
    {
        var channel = "test:" + Guid.NewGuid().ToString("N");
        using var h1 = Host(channel, RedisTestServer.ConnectionString!);
        using var h2 = Host(channel, RedisTestServer.ConnectionString!);
        var (me, eMe) = await Listen(h2, "me@alpha.test", null);
        var (other, eOther) = await Listen(h2, "other@alpha.test", null);
        await using (me) await using (other)
        {
            await h1.Services.GetRequiredService<IRealtimePublisher>().NotificationCreatedAsync(WorkspaceIds.Default, UserId(h2, "me@alpha.test"), "n-1");
            Assert.Equal(["NotificationCreated n-1"], await Drain(eMe, TimeSpan.FromSeconds(3)));
            Assert.Empty(await Drain(eOther, TimeSpan.FromSeconds(1)));
        }
    }

    [RedisFact]
    public async Task A_message_put_on_the_channel_by_something_else_cannot_reach_a_tenant_it_does_not_name_or_everyone()
    {
        var channel = "test:" + Guid.NewGuid().ToString("N");
        using var h = Host(channel, RedisTestServer.ConnectionString!);
        var (a, ea) = await Listen(h, "a@alpha.test", null);
        var (b, eb) = await Listen(h, "b@beta.test", "w-beta");
        await using (a) await using (b)
        {
            using var mux = await ConnectionMultiplexer.ConnectAsync(RedisTestServer.ConnectionString!);
            var sub = mux.GetSubscriber();
            string Json(string? group, string method) => System.Text.Json.JsonSerializer.Serialize(new RealtimeEnvelope(Guid.NewGuid().ToString("N"), "intruder", group, method, "[\"x\",1]"));
            await sub.PublishAsync(RedisChannel.Literal(channel), Json("*", "TrainChanged"));                    // outside the workspace namespace
            await sub.PublishAsync(RedisChannel.Literal(channel), Json("default", "TrainChanged"));             // a bare name that is nobody's group
            await sub.PublishAsync(RedisChannel.Literal(channel), Json(null, "TrainChanged"));                  // "everyone" is for host-wide alerts only
            await sub.PublishAsync(RedisChannel.Literal(channel), "not json");
            await sub.PublishAsync(RedisChannel.Literal(channel), Json("ws:w-beta", "TrainChanged"));          // a well-formed push to B: delivered to B and only B
            Assert.Equal(["TrainChanged x 1"], await Drain(eb, TimeSpan.FromSeconds(3)));
            Assert.Empty(await Drain(ea, TimeSpan.FromSeconds(1)));
        }
    }

    [RedisFact]
    public async Task A_host_that_cannot_publish_still_changes_and_pushes_locally_and_raises_one_alert_per_outage()
    {
        var alerts = new RecordingAlerts();
        using var f = new ApiFactory(settings: new Dictionary<string, string>()) { ConfigureServices = s => { s.RemoveAll<IRealtimeBackplane>(); s.AddSingleton<IRealtimeBackplane>(new FailingBackplane()); s.RemoveAll<IAlertSink>(); s.AddSingleton<IAlertSink>(alerts); } };
        var (a, ea) = await Listen(f, "a@alpha.test", null);
        await using (a)
        {
            var publisher = f.Services.GetRequiredService<IRealtimePublisher>();
            await publisher.TrainChangedAsync(WorkspaceIds.Default, "t1", 1);   // does not throw
            await publisher.TrainChangedAsync(WorkspaceIds.Default, "t1", 2);
            Assert.Equal(["TrainChanged t1 1", "TrainChanged t1 2"], await Drain(ea, TimeSpan.FromSeconds(3)));
            Assert.Single(alerts.Raised, r => r.Kind == "BackplaneFailed");
        }
    }

    [Fact]
    public void Redis_without_a_connection_string_or_unreachable_stops_the_start_naming_the_key()
    {
        var none = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Realtime:Backplane"] = "Redis" }).Build();
        var ex = Assert.Throws<InvalidOperationException>(() => RealtimeBackplanes.From(none, Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance));
        Assert.Contains("Realtime:Redis:ConnectionString", ex.Message);

        var l = new TcpListener(IPAddress.Loopback, 0); l.Start(); var closed = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop();
        var down = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Realtime:Backplane"] = "Redis", ["Realtime:Redis:ConnectionString"] = $"127.0.0.1:{closed}", ["Realtime:Redis:ConnectTimeoutSeconds"] = "1" }).Build();
        var ex2 = Assert.Throws<InvalidOperationException>(() => RealtimeBackplanes.From(down, Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance));
        Assert.Contains("Redis cannot be reached", ex2.Message);
    }

    [Theory]
    [InlineData("ws:w1", "TrainChanged", "[]", true)]
    [InlineData("ws:w1:u:u1", "NotificationCreated", "[\"n\"]", true)]
    [InlineData(null, "SyncAlertRaised", "[\"a\"]", true)]
    [InlineData(null, "TrainChanged", "[]", false)]            // everyone: only host-wide methods
    [InlineData("w1", "TrainChanged", "[]", false)]            // not in the workspace namespace
    [InlineData("ws:", "TrainChanged", "[]", false)]
    [InlineData("ws:w1", "bad name", "[]", false)]
    [InlineData("ws:w1", "TrainChanged", "{}", false)]
    [InlineData("ws:w1", "TrainChanged", "not json", false)]
    public void The_envelope_guard_accepts_only_workspace_groups_and_host_wide_methods(string? group, string method, string args, bool ok) =>
        Assert.Equal(ok, RealtimeEnvelopeGuard.Check(new RealtimeEnvelope("1", "o", group, method, args)) is null);

    private sealed class FailingBackplane : IRealtimeBackplane
    {
        public string Name => "Failing";
        public Task PublishAsync(RealtimeEnvelope envelope, CancellationToken ct = default) => throw new InvalidOperationException("redis is down");
        public IDisposable Subscribe(string hostId, Func<RealtimeEnvelope, Task> deliver) => new Nothing();
        private sealed class Nothing : IDisposable { public void Dispose() { } }
    }

    private sealed class RecordingAlerts : IAlertSink
    {
        public List<(string Source, string Kind, string Key)> Raised { get; } = [];
        public Task RaiseAsync(string sourceSystem, string kind, string key, string message, CancellationToken ct = default) { lock (Raised) Raised.Add((sourceSystem, kind, key)); return Task.CompletedTask; }
    }
}

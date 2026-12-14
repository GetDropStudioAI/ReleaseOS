using Microsoft.Extensions.Configuration;
using ReleaseMgmt.Api.Realtime;

namespace ReleaseMgmt.Api.Tests;

/// <summary>REOS-201: the SignalR backplane seam. The default sends nothing anywhere (single-process mode); a linked bus stands in for a shared channel so two "hosts" can be proved to hear each other and only each other.</summary>
public class RealtimeBackplaneTests
{
    private static RealtimeEnvelope Env(string origin, string? group = "ws:a") => new(Guid.NewGuid().ToString("N"), origin, group, "TrainChanged", "[\"t1\",3]");

    [Fact]
    public async Task The_default_is_single_process_nothing_leaves_and_nothing_arrives()
    {
        var b = InProcessRealtimeBackplane.From(new ConfigurationBuilder().Build());
        var heard = 0;
        using var sub = b.Subscribe("host-a", _ => { heard++; return Task.CompletedTask; });
        await b.PublishAsync(Env("host-a")); await b.PublishAsync(Env("host-b"));
        Assert.Equal("InProcess", b.Name);
        Assert.Equal(0, heard);
    }

    [Fact]
    public async Task Linked_hosts_hear_every_other_hosts_push_and_never_their_own()
    {
        var bus = InProcessRealtimeBackplane.Linked();
        var a = new List<RealtimeEnvelope>(); var b = new List<RealtimeEnvelope>(); var c = new List<RealtimeEnvelope>();
        using var sa = bus.Subscribe("host-a", e => { a.Add(e); return Task.CompletedTask; });
        using var sb = bus.Subscribe("host-b", e => { b.Add(e); return Task.CompletedTask; });
        using var sc = bus.Subscribe("host-c", e => { c.Add(e); return Task.CompletedTask; });

        var push = Env("host-a", TrainsHub.WorkspaceGroup("ws-1"));
        await bus.PublishAsync(push);

        Assert.Empty(a);                                                   // the origin already delivered it to its own clients
        Assert.Equal([push], b); Assert.Equal([push], c);
        Assert.Equal(TrainsHub.WorkspaceGroup("ws-1"), b[0].Group);       // the group travels with it: a receiving host sends to that workspace's connections only

        sb.Dispose();                                                      // a host that stops listening hears nothing more
        await bus.PublishAsync(Env("host-c"));
        Assert.Single(b); Assert.Single(a, e => e.Origin == "host-c");
    }

    [Fact]
    public void A_backplane_that_is_not_built_stops_the_start_naming_the_key()
    {
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Realtime:Backplane"] = "Redis" }).Build();
        var ex = Assert.Throws<InvalidOperationException>(() => InProcessRealtimeBackplane.From(cfg));
        Assert.Contains("Realtime:Backplane", ex.Message);
        Assert.Contains("Redis", ex.Message);
    }
}

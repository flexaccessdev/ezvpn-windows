using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Ezvpn.Core.Interop;
using Ezvpn.Core.Ipc;
using Xunit;

namespace Ezvpn.Core.Tests;

/// <summary>
/// The app/service protocol, both real ends over a real pipe:
/// <see cref="ServiceTunnel"/> (the app) against <see cref="ServiceConnection"/>
/// (the service), with a fake in place of <c>ezvpn.dll</c>.
/// </summary>
public class ServiceIpcTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private const string Config =
        """{"server_node_id":"abc","auth_key":"mldsa87-sec:SECRET","relay_urls":["https://relay.example/"],"relay_auth_token":"TOKEN","relay_quic_addr_discovery":false,"routes":["10.0.0.0/8"],"routes6":["fd00::/8"]}""";

    [Fact]
    public async Task Start_Status_ConnPath_Stop_RoundTrip()
    {
        await using var service = await Service.StartAsync();

        var tunnel = await ServiceTunnel.StartAsync(service.Client, "work", Config, _ => { }).WaitAsync(Patience);

        // The core got the config exactly as the app built it.
        Assert.Equal(Config, Assert.Single(service.Core.Configs));

        var status = await tunnel.TryGetStatusAsync().WaitAsync(Patience);
        Assert.NotNull(status);
        Assert.True(status.IsConnected);
        Assert.Equal("10.0.0.2", status.AssignedIp);

        var path = await tunnel.TryGetConnPathAsync().WaitAsync(Patience);
        Assert.NotNull(path);
        Assert.Single(path.Paths);

        await tunnel.DisposeAsync().AsTask().WaitAsync(Patience);

        // Stop waited for the teardown, and the next tunnel may start.
        Assert.Equal(1, service.Core.Tunnel!.Disposals);
        Assert.True(await service.Gate.EnterForTestAsync());
        await service.Served.WaitAsync(Patience);
    }

    [Fact]
    public async Task Start_Failure_CarriesTheCoresMessage_AndFreesTheTunnelSlot()
    {
        await using var service = await Service.StartAsync();
        service.Core.FailWith = "Invalid server_node_id";

        var ex = await Assert.ThrowsAsync<EzvpnException>(
            () => ServiceTunnel.StartAsync(service.Client, "work", Config, _ => { }).WaitAsync(Patience));

        Assert.Equal("Invalid server_node_id", ex.Message);
        await service.Served.WaitAsync(Patience);
        Assert.True(await service.Gate.EnterForTestAsync());
    }

    [Fact]
    public async Task Events_ArriveInOrder_WithTheirMessages()
    {
        await using var service = await Service.StartAsync();
        var events = new BlockingCollection<EzvpnEvent>();

        await using var tunnel = await ServiceTunnel.StartAsync(service.Client, "work", Config, events.Add).WaitAsync(Patience);
        service.Core.Raise(new EzvpnEvent(EzvpnEventKind.Connected, null));
        service.Core.Raise(new EzvpnEvent(EzvpnEventKind.Reconnecting, "timed out"));
        service.Core.Raise(new EzvpnEvent(EzvpnEventKind.Ended, "Gave up after 3 reconnect attempt(s): timed out"));

        Assert.Equal(new EzvpnEvent(EzvpnEventKind.Connected, null), Take(events));
        Assert.Equal(new EzvpnEvent(EzvpnEventKind.Reconnecting, "timed out"), Take(events));
        Assert.Equal(
            new EzvpnEvent(EzvpnEventKind.Ended, "Gave up after 3 reconnect attempt(s): timed out"), Take(events));
    }

    [Fact]
    public async Task ClosingThePipe_WithoutStop_TearsTheTunnelDown()
    {
        await using var service = await Service.StartAsync();
        await ServiceTunnel.StartAsync(service.Client, "work", Config, _ => { }).WaitAsync(Patience);

        // The app is killed: no stop request, the pipe just closes.
        await service.Client.DisposeAsync();

        await service.Served.WaitAsync(Patience);
        Assert.Equal(1, service.Core.Tunnel!.Disposals);
        Assert.True(await service.Gate.EnterForTestAsync());
    }

    [Fact]
    public async Task ServiceStopping_TearsTheTunnelDown_AndTheAppIsToldItEnded()
    {
        await using var service = await Service.StartAsync();
        var events = new BlockingCollection<EzvpnEvent>();
        await using var tunnel = await ServiceTunnel.StartAsync(service.Client, "work", Config, events.Add).WaitAsync(Patience);

        service.Stop();
        await service.Served.WaitAsync(Patience);
        Assert.Equal(1, service.Core.Tunnel!.Disposals);

        // The service's side of the pipe goes (as when its process ends).
        await service.Server.DisposeAsync();
        var ended = Take(events);
        Assert.Equal(EzvpnEventKind.Ended, ended.Kind);
        Assert.Equal(ServiceTunnel.LostMessage, ended.Message);
        // What a caller that missed the event has to go on.
        Assert.True(tunnel.IsLost);
        Assert.Null(await tunnel.TryGetStatusAsync().WaitAsync(Patience));
    }

    [Fact]
    public async Task SecondConnection_IsRefused_WhileAnotherHoldsTheTunnel()
    {
        var gate = new TunnelGate();
        await using var first = await Service.StartAsync(gate);
        await using var second = await Service.StartAsync(gate, gateWait: TimeSpan.FromMilliseconds(50));
        await using var held = await ServiceTunnel.StartAsync(first.Client, "work", Config, _ => { }).WaitAsync(Patience);

        var ex = await Assert.ThrowsAsync<EzvpnException>(
            () => ServiceTunnel.StartAsync(second.Client, "home", Config, _ => { }).WaitAsync(Patience));

        Assert.Contains("Another ezvpn session", ex.Message);
        Assert.Empty(second.Core.Configs);
    }

    [Fact]
    public async Task SecondConnection_Starts_OnceTheFirstTunnelIsDown()
    {
        var gate = new TunnelGate();
        await using var first = await Service.StartAsync(gate);
        await using var second = await Service.StartAsync(gate);
        var held = await ServiceTunnel.StartAsync(first.Client, "work", Config, _ => { }).WaitAsync(Patience);

        // The second start waits for the first tunnel's teardown rather than failing.
        var starting = ServiceTunnel.StartAsync(second.Client, "home", Config, _ => { });
        await held.DisposeAsync().AsTask().WaitAsync(Patience);

        await using var next = await starting.WaitAsync(Patience);
        Assert.Single(second.Core.Configs);
    }

    [Fact]
    public async Task Probe_ReturnsTheServiceVersion()
    {
        await using var service = await Service.StartAsync();

        Assert.Equal("v9.9.9", await ServiceTunnel.ProbeAsync(service.Client).WaitAsync(Patience));

        await service.Served.WaitAsync(Patience);
        Assert.Empty(service.Core.Configs);
    }

    [Fact]
    public async Task AnotherBuildsProtocol_IsRefused_WithAMessage()
    {
        await using var service = await Service.StartAsync();

        await service.SendRawAsync("""{"id":1,"op":"hello","ipc":0}""");

        Assert.Contains("different builds", await service.ReadRawAsync());
        // The service hangs up after refusing.
        await service.Served.WaitAsync(Patience);
    }

    [Fact]
    public async Task RequestBeforeHello_IsRefused()
    {
        await using var service = await Service.StartAsync();

        await service.SendRawAsync("""{"id":1,"op":"start","config":"{}"}""");

        Assert.Contains("\"ok\":false", await service.ReadRawAsync());
        await service.Served.WaitAsync(Patience);
        Assert.Empty(service.Core.Configs);
    }

    [Fact]
    public async Task OversizedRequest_EndsTheConnection()
    {
        await using var service = await Service.StartAsync();

        // No newline, and more than the service will buffer for one line.
        var junk = new byte[ServiceConnection.MaxRequestBytes + 64 * 1024];
        Array.Fill(junk, (byte)'a');
        _ = service.Client.WriteAsync(junk).AsTask();

        await service.Served.WaitAsync(Patience);
    }

    [Fact]
    public async Task OversizedLine_IsRefused_EvenWhenItsNewlineArrivesWithIt()
    {
        const int limit = 1000;
        var atLimit = new byte[limit + 1];
        Array.Fill(atLimit, (byte)'a');
        atLimit[^1] = (byte)'\n';
        var line = await new LineReader(new MemoryStream(atLimit), limit).ReadLineAsync(CancellationToken.None);
        Assert.Equal(limit, line?.Length);

        // One read brings in the whole line, newline included.
        var over = new byte[limit + 2];
        Array.Fill(over, (byte)'a');
        over[^1] = (byte)'\n';
        await Assert.ThrowsAsync<InvalidDataException>(
            () => new LineReader(new MemoryStream(over), limit).ReadLineAsync(CancellationToken.None));
    }

    [Fact]
    public async Task ConnectionThatNeverSaysHello_IsHungUpOn()
    {
        await using var service = await Service.StartAsync(idleWait: TimeSpan.FromMilliseconds(200));

        await service.Served.WaitAsync(Patience);
    }

    [Fact]
    public async Task ConnectionThatSaysHello_AndStartsNothing_IsHungUpOn()
    {
        await using var service = await Service.StartAsync(idleWait: TimeSpan.FromMilliseconds(500));

        await service.SendRawAsync($$"""{"id":1,"op":"hello","ipc":{{ServicePipe.ProtocolVersion}}}""");
        Assert.Contains("\"ok\":true", await service.ReadRawAsync());

        await service.Served.WaitAsync(Patience);
        Assert.Empty(service.Core.Configs);
    }

    [Fact]
    public async Task ConnectionWhoseTunnelWasStopped_IsHungUpOn()
    {
        await using var service = await Service.StartAsync(idleWait: TimeSpan.FromMilliseconds(500));

        await service.SendRawAsync($$"""{"id":1,"op":"hello","ipc":{{ServicePipe.ProtocolVersion}}}""");
        Assert.Contains("\"ok\":true", await service.ReadRawAsync());
        await service.SendRawAsync("""{"id":2,"op":"start","name":"work","config":"{}"}""");
        Assert.Contains("\"ok\":true", await service.ReadRawAsync());
        await service.SendRawAsync("""{"id":3,"op":"stop"}""");
        Assert.Contains("\"ok\":true", await service.ReadRawAsync());

        await service.Served.WaitAsync(Patience);
        Assert.Equal(1, service.Core.Tunnel!.Disposals);
    }

    [Fact]
    public async Task ConnectionWithATunnel_OutlivesTheIdleDeadline()
    {
        var idleWait = TimeSpan.FromMilliseconds(500);
        await using var service = await Service.StartAsync(idleWait: idleWait);

        await using var tunnel = await ServiceTunnel.StartAsync(service.Client, "work", Config, _ => { }).WaitAsync(Patience);
        await Task.Delay(idleWait * 3);

        Assert.True((await tunnel.TryGetStatusAsync().WaitAsync(Patience))?.IsConnected);
        Assert.False(service.Served.IsCompleted);
    }

    [Fact]
    public async Task StartThatWaitsForTheTunnelSlot_OutlivesTheIdleDeadline()
    {
        var gate = new TunnelGate();
        var idleWait = TimeSpan.FromMilliseconds(500);
        await using var first = await Service.StartAsync(gate);
        await using var second = await Service.StartAsync(gate, idleWait: idleWait);
        var held = await ServiceTunnel.StartAsync(first.Client, "work", Config, _ => { }).WaitAsync(Patience);

        var starting = ServiceTunnel.StartAsync(second.Client, "home", Config, _ => { });
        await Task.Delay(idleWait * 3);
        await held.DisposeAsync().AsTask().WaitAsync(Patience);

        await using var next = await starting.WaitAsync(Patience);
        Assert.Single(second.Core.Configs);
    }

    [Fact]
    public async Task CancelledStart_IsLetGoOf_WhileItWaitsForTheTunnelSlot()
    {
        var gate = new TunnelGate();
        await using var first = await Service.StartAsync(gate);
        await using var second = await Service.StartAsync(gate);
        await using var held = await ServiceTunnel.StartAsync(first.Client, "work", Config, _ => { }).WaitAsync(Patience);

        // The second start is waiting for the first tunnel when its caller gives up.
        using var cancel = new CancellationTokenSource();
        var starting = ServiceTunnel.StartAsync(second.Client, "home", Config, _ => { }, cancel.Token);
        await Task.Delay(200);
        cancel.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => starting.WaitAsync(Patience));
        // Its connection is closed, and the service is done with it at once:
        // it does not go on waiting (30 s) for a tunnel nobody wants.
        await second.Served.WaitAsync(Patience);
        Assert.Empty(second.Core.Configs);
        // The first tunnel was not disturbed, and still has the slot.
        Assert.True((await held.TryGetStatusAsync().WaitAsync(Patience))?.IsConnected);
        Assert.Equal(0, first.Core.Tunnel!.Disposals);
    }

    [Fact]
    public async Task ConnectionThatStopsReadingItsReplies_IsHungUpOn()
    {
        await using var service = await Service.StartAsync(idleWait: TimeSpan.FromMilliseconds(500));

        // Greeted, no tunnel, and far more requests than the service will
        // queue replies for, none of which is ever read.
        var requests = new StringBuilder($$"""{"id":1,"op":"hello","ipc":{{ServicePipe.ProtocolVersion}}}""" + "\n");
        for (var id = 2; id < 20_000; id++)
        {
            requests.Append($$"""{"id":{{id}},"op":"status"}""").Append('\n');
        }
        _ = service.Client.WriteAsync(Encoding.UTF8.GetBytes(requests.ToString())).AsTask();

        await service.Served.WaitAsync(Patience);
    }

    [Fact]
    public async Task CancelledStart_DoesNotWaitForAServiceThatNeverAnswers()
    {
        // A pipe whose other end reads nothing and says nothing.
        var name = "ezvpn-test-" + Guid.NewGuid().ToString("N");
        await using var server = new NamedPipeServerStream(
            name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        var accepted = server.WaitForConnectionAsync();
        await client.ConnectAsync((int)Patience.TotalMilliseconds);
        await accepted.WaitAsync(Patience);

        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        // Well inside the 5 s the hello is given.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => ServiceTunnel.StartAsync(client, "work", Config, _ => { }, cancel.Token).WaitAsync(TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public async Task ServiceThatNeverAnswers_IsGivenUpOn()
    {
        // A pipe whose other end reads nothing and says nothing.
        var name = "ezvpn-test-" + Guid.NewGuid().ToString("N");
        await using var server = new NamedPipeServerStream(
            name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        var accepted = server.WaitForConnectionAsync();
        await client.ConnectAsync((int)Patience.TotalMilliseconds);
        await accepted.WaitAsync(Patience);

        var ex = await Assert.ThrowsAsync<ServiceUnavailableException>(
            () => ServiceTunnel.StartAsync(client, "work", Config, _ => { }).WaitAsync(TimeSpan.FromSeconds(30)));

        Assert.Contains("did not answer", ex.Message);
    }

    [Fact]
    public async Task Log_NamesTheProfileAndRoutes_ButNeverTheSecrets()
    {
        await using var service = await Service.StartAsync();

        await using var tunnel = await ServiceTunnel.StartAsync(
            service.Client, "work\nforged line", Config, _ => { }).WaitAsync(Patience);

        var log = string.Join("\n", service.Log);
        Assert.Contains("connect 'work forged line': 1 custom relay(s), QUIC address discovery off, routes [10.0.0.0/8], routes6 [fd00::/8]", log);
        Assert.DoesNotContain("SECRET", log);
        Assert.DoesNotContain("TOKEN", log);
    }

    [Fact]
    // The attribute is for the platform analyzer, which doesn't see the guard
    // below from inside a lambda; the guard is what keeps this a no-op elsewhere.
    [SupportedOSPlatform("windows")]
    public void PipeSecurity_LetsInteractiveUsersConnect_ButNotServeThePipe()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var rules = ServicePipeEndpoint.CreateSecurity()
            .GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier))
            .Cast<PipeAccessRule>()
            .ToList();

        Assert.All(rules, rule => Assert.Equal(AccessControlType.Allow, rule.AccessControlType));
        Assert.Equal(3, rules.Count);
        var interactive = Assert.Single(
            rules, rule => rule.IdentityReference.Equals(new SecurityIdentifier(WellKnownSidType.InteractiveSid, null)));
        Assert.True(interactive.PipeAccessRights.HasFlag(PipeAccessRights.ReadData));
        Assert.True(interactive.PipeAccessRights.HasFlag(PipeAccessRights.WriteData));
        // Creating an instance would let a user answer other users' connections.
        Assert.False(interactive.PipeAccessRights.HasFlag(PipeAccessRights.CreateNewInstance));
        Assert.False(interactive.PipeAccessRights.HasFlag(PipeAccessRights.ChangePermissions));
    }

    [Fact]
    public async Task SecuredPipe_CarriesATunnel_EndToEnd()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        // The service's own listen and connect code, under a name of the test's
        // (the real one sits under ProtectedPrefix\Administrators, which only
        // an elevated process may create).
        var name = "ezvpn-test-" + Guid.NewGuid().ToString("N");
        await using var server = ServicePipeEndpoint.Listen(name);
        var accepted = server.WaitForConnectionAsync();
        await using var client = await ServicePipeEndpoint.ConnectAsync(name, Patience);
        await accepted.WaitAsync(Patience);

        var core = new FakeCore();
        var served = new ServiceConnection(server, core.Start, new TunnelGate(), "v9.9.9", _ => { })
            .RunAsync(CancellationToken.None);
        var tunnel = await ServiceTunnel.StartAsync(client, "work", Config, _ => { }).WaitAsync(Patience);
        Assert.True((await tunnel.TryGetStatusAsync().WaitAsync(Patience))?.IsConnected);
        await tunnel.DisposeAsync().AsTask().WaitAsync(Patience);
        await served.WaitAsync(Patience);
    }

    [Fact]
    // The attribute is for the platform analyzer, which doesn't see the guard
    // below from inside a lambda; the guard is what keeps this a no-op elsewhere.
    [SupportedOSPlatform("windows")]
    public async Task Connect_ToAPipeNobodyServes_SaysTheServiceIsNotRunning()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var ex = await Assert.ThrowsAsync<ServiceUnavailableException>(
            () => ServicePipeEndpoint.ConnectAsync("ezvpn-test-" + Guid.NewGuid().ToString("N"), TimeSpan.FromMilliseconds(200)));

        Assert.Contains("isn't running", ex.Message);
    }

    private static EzvpnEvent Take(BlockingCollection<EzvpnEvent> events) =>
        events.TryTake(out var ev, Patience) ? ev : throw new TimeoutException("No event arrived.");

    /// <summary>A stand-in for <c>ezvpn.dll</c>.</summary>
    private sealed class FakeCore
    {
        private Action<EzvpnEvent>? _onEvent;

        public ConcurrentQueue<string> Configs { get; } = new();

        public FakeTunnel? Tunnel { get; private set; }

        public string? FailWith { get; set; }

        public ITunnel Start(string configJson, Action<EzvpnEvent> onEvent)
        {
            if (FailWith is { } message)
            {
                throw new EzvpnException(message);
            }
            Configs.Enqueue(configJson);
            _onEvent = onEvent;
            return Tunnel = new FakeTunnel();
        }

        public void Raise(EzvpnEvent ev) => _onEvent!(ev);
    }

    private sealed class FakeTunnel : ITunnel
    {
        private int _disposals;

        public int Disposals => _disposals;

        public string? TryGetStatusJson() => """{"state":"connected","assigned_ip":"10.0.0.2"}""";

        public string? TryGetConnPathJson() =>
            """{"paths":[{"kind":"direct","display":"Direct 1.2.3.4:1 (rtt 1ms)","selected":true}],"custom_relays":[]}""";

        public void Dispose() => Interlocked.Increment(ref _disposals);
    }

    /// <summary>One <see cref="ServiceConnection"/> serving one end of a connected pipe.</summary>
    private sealed class Service : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stopping = new();

        private Service(Stream server, Stream client, TunnelGate gate)
        {
            Server = server;
            Client = client;
            Gate = gate;
        }

        public FakeCore Core { get; } = new();

        public ConcurrentQueue<string> Log { get; } = new();

        public TunnelGate Gate { get; }

        public Stream Server { get; }

        /// <summary>The app's end.</summary>
        public Stream Client { get; }

        /// <summary>Completes when the connection has been served to its end.</summary>
        public Task Served { get; private set; } = Task.CompletedTask;

        public static async Task<Service> StartAsync(
            TunnelGate? gate = null, TimeSpan? gateWait = null, TimeSpan? idleWait = null)
        {
            var name = "ezvpn-test-" + Guid.NewGuid().ToString("N");
            var server = new NamedPipeServerStream(
                name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
            var accepted = server.WaitForConnectionAsync();
            await client.ConnectAsync((int)Patience.TotalMilliseconds);
            await accepted.WaitAsync(Patience);

            var service = new Service(server, client, gate ?? new TunnelGate());
            service.Served = new ServiceConnection(
                server, service.Core.Start, service.Gate, "v9.9.9", service.Log.Enqueue, gateWait, idleWait)
                .RunAsync(service._stopping.Token);
            return service;
        }

        /// <summary>What the service stopping does to a connection.</summary>
        public void Stop() => _stopping.Cancel();

        public async Task SendRawAsync(string line) =>
            await Client.WriteAsync(Encoding.UTF8.GetBytes(line + "\n")).AsTask().WaitAsync(Patience);

        public async Task<string> ReadRawAsync()
        {
            var buffer = new byte[4096];
            var read = await Client.ReadAsync(buffer).AsTask().WaitAsync(Patience);
            return Encoding.UTF8.GetString(buffer, 0, read);
        }

        public async ValueTask DisposeAsync()
        {
            _stopping.Cancel();
            await Client.DisposeAsync();
            try
            {
                await Served.WaitAsync(Patience);
            }
            catch (TimeoutException)
            {
            }
            await Server.DisposeAsync();
        }
    }
}

internal static class TunnelGateTestExtensions
{
    /// <summary>Whether the tunnel slot is free (and take it), without waiting long.</summary>
    public static Task<bool> EnterForTestAsync(this TunnelGate gate) => gate.EnterAsync(TimeSpan.FromSeconds(5));
}

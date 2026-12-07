using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Ezvpn.Core.Interop;

namespace Ezvpn.Core.Ipc;

/// <summary>
/// The one tunnel a machine runs at a time (they share the wintun adapter, the
/// routes and the core's single-instance lock). A connection holds it from its
/// start until its tunnel is torn down.
/// </summary>
public sealed class TunnelGate
{
    private readonly SemaphoreSlim _slot = new(1, 1);

    internal Task<bool> EnterAsync(TimeSpan wait, CancellationToken cancel = default) => _slot.WaitAsync(wait, cancel);

    internal void Exit() => _slot.Release();
}

/// <summary>
/// The service's end of one app connection (see <see cref="IpcMessage"/> for
/// the protocol). The connection owns the tunnel it starts: a stop request, the
/// app closing the pipe (quit, crash, logoff) and the service stopping all tear
/// it down, so a tunnel never outlives the app that asked for it.
///
/// Everything a client sends is untrusted — any interactive user may connect —
/// so a line is bounded, replies are never queued without bound, and the config
/// goes to the core unchanged for the core to validate. Nothing in it names a
/// program or a file for the service to run or write.
/// </summary>
public sealed class ServiceConnection
{
    /// <summary>The longest request line: a config with its keys is a few KiB.</summary>
    public const int MaxRequestBytes = 256 * 1024;

    // Replies and events waiting for the app to read them. The read loop waits
    // for room (so an app that stops reading stops being read); events and
    // late replies are dropped instead, never the tunnel's thread held.
    private const int OutboundCapacity = 256;

    // Requests still waiting for the lifecycle lock, and connection-path
    // queries in flight (each one makes the relays' health requests).
    private const int MaxQueuedLifecycle = 4;
    private const int MaxQueries = 2;

    private static readonly TimeSpan FlushTimeout = TimeSpan.FromSeconds(2);

    private readonly Stream _stream;
    private readonly TunnelStarter _start;
    private readonly TunnelGate _gate;
    private readonly string _version;
    private readonly Action<string> _log;
    private readonly TimeSpan _gateWait;
    private readonly TimeSpan _idleWait;
    // Cancels the read loop when the connection has gone too long without a tunnel.
    private CancellationTokenSource? _idle;
    // Start requests accepted and not yet answered.
    private int _starts;
    private readonly Channel<byte[]> _outbound = Channel.CreateBounded<byte[]>(
        new BoundedChannelOptions(OutboundCapacity) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });

    // Start, stop and the final cleanup, one at a time.
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly object _sync = new();

    private ITunnel? _tunnel;
    private bool _holdsGate;
    private bool _greeted;
    // Cancelled when the read loop is over: the app hung up, or is being hung up on.
    private readonly CancellationTokenSource _gone = new();
    private int _queuedLifecycle;
    private int _queries;
    // Every start/stop dispatched so far, and every query: none of them faults.
    private Task _work = Task.CompletedTask;
    private Task _queryWork = Task.CompletedTask;

    /// <param name="stream">The connected pipe. The caller disposes it after <see cref="RunAsync"/>.</param>
    /// <param name="start">Starts a tunnel (<see cref="EzvpnSession.Start"/> in the service).</param>
    /// <param name="gate">Shared by every connection of the service.</param>
    /// <param name="version">The service's version, told to the app in the <c>hello</c> reply.</param>
    /// <param name="log">Takes one log line; must not block.</param>
    /// <param name="gateWait">How long a start waits for another connection's tunnel to finish tearing down.</param>
    /// <param name="idleWait">How long a connection may stay open with no tunnel and no start under way.</param>
    public ServiceConnection(
        Stream stream, TunnelStarter start, TunnelGate gate, string version, Action<string> log,
        TimeSpan? gateWait = null, TimeSpan? idleWait = null)
    {
        _stream = stream;
        _start = start;
        _gate = gate;
        _version = version;
        _log = log;
        // Long enough for a start the app gave up on to finish and be torn
        // down: the core takes up to 13 s to bring its endpoint online, and
        // its stop a few more.
        _gateWait = gateWait ?? TimeSpan.FromSeconds(30);
        _idleWait = idleWait ?? TimeSpan.FromSeconds(10);
    }

    /// <summary>
    /// Serve the connection until the app closes it, breaks the protocol, or
    /// <paramref name="cancel"/> fires (the service is stopping). Returns once
    /// the connection's tunnel is torn down. Never throws.
    /// </summary>
    public async Task RunAsync(CancellationToken cancel)
    {
        var writer = Task.Run(WriteLoopAsync, CancellationToken.None);
        // The app asks for its tunnel the moment it connects, and closes the
        // connection when the tunnel is stopped. One that sits there with no
        // tunnel (never greets, greets and stops, starts none after a stop)
        // is hung up on, so it can't hold one of the service's connections
        // for nothing.
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        _idle = idle;
        UpdateIdle();
        try
        {
            var reader = new LineReader(_stream, MaxRequestBytes);
            while (await reader.ReadLineAsync(idle.Token).ConfigureAwait(false) is { } line)
            {
                // Under the same deadline as the read: a reply can wait for
                // room behind an app that has stopped reading.
                if (!await HandleAsync(line, idle.Token).ConfigureAwait(false))
                {
                    break;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException
            or InvalidDataException or ChannelClosedException)
        {
            // The app went away, sent an oversized line or asked for no
            // tunnel, or the service is stopping.
        }
        catch (Exception ex)
        {
            _log($"connection failed: {ex}");
        }
        _gone.Cancel();

        try
        {
            // A start still running has to finish before its tunnel can be stopped.
            Task work;
            lock (_sync)
            {
                work = _work;
            }
            await work.ConfigureAwait(false);
            await StopTunnelAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log($"connection cleanup failed: {ex}");
        }

        // Let the last replies out, but don't wait on an app that isn't reading:
        // the caller's dispose of the pipe ends a write still stuck after this.
        _outbound.Writer.TryComplete();
        await Task.WhenAny(writer, Task.Delay(FlushTimeout, CancellationToken.None)).ConfigureAwait(false);
    }

    /// <summary>Act on one request line. False ends the connection.</summary>
    private async Task<bool> HandleAsync(string line, CancellationToken cancel)
    {
        var request = IpcMessage.Parse(line);
        if (request?.Op is not { } op)
        {
            await ReplyAsync(Failure(request?.Id, "Malformed request."), cancel).ConfigureAwait(false);
            return false;
        }

        if (!_greeted)
        {
            if (op != IpcMessage.OpHello)
            {
                await ReplyAsync(Failure(request.Id, "The first request must be hello."), cancel).ConfigureAwait(false);
                return false;
            }
            if (request.Ipc != ServicePipe.ProtocolVersion)
            {
                await ReplyAsync(
                    Failure(request.Id,
                        $"The ezvpn service ({_version}) and this app are from different builds. Set up the service again from this app."),
                    cancel).ConfigureAwait(false);
                return false;
            }
            _greeted = true;
            await ReplyAsync(new IpcMessage { Id = request.Id, Ok = true, Message = _version }, cancel).ConfigureAwait(false);
            return true;
        }

        switch (op)
        {
            case IpcMessage.OpStart:
            case IpcMessage.OpStop:
                if (Interlocked.Increment(ref _queuedLifecycle) > MaxQueuedLifecycle)
                {
                    Interlocked.Decrement(ref _queuedLifecycle);
                    await ReplyAsync(Failure(request.Id, "Too many requests are waiting."), cancel).ConfigureAwait(false);
                    return true;
                }
                if (op == IpcMessage.OpStart)
                {
                    // Not idle until the start has failed or its tunnel is stopped.
                    lock (_sync)
                    {
                        _starts++;
                    }
                    UpdateIdle();
                }
                var lifecycle = Task.Run(
                    () => op == IpcMessage.OpStart ? StartAsync(request) : StopAsync(request), CancellationToken.None);
                lock (_sync)
                {
                    _work = Task.WhenAll(_work, lifecycle);
                }
                return true;

            case IpcMessage.OpStatus:
                await ReplyAsync(
                    new IpcMessage { Id = request.Id, Ok = true, Json = Query(t => t.TryGetStatusJson()) },
                    cancel).ConfigureAwait(false);
                return true;

            case IpcMessage.OpConnPath:
                if (Interlocked.Increment(ref _queries) > MaxQueries)
                {
                    Interlocked.Decrement(ref _queries);
                    await ReplyAsync(Failure(request.Id, "A connection-path query is already running."), cancel)
                        .ConfigureAwait(false);
                    return true;
                }
                // Off the read loop: it waits on the relays' health requests,
                // and a stop must still get through meanwhile.
                var query = Task.Run(() =>
                {
                    try
                    {
                        Post(new IpcMessage { Id = request.Id, Ok = true, Json = Query(t => t.TryGetConnPathJson()) });
                    }
                    finally
                    {
                        Interlocked.Decrement(ref _queries);
                    }
                }, CancellationToken.None);
                lock (_sync)
                {
                    _queryWork = Task.WhenAll(_queryWork, query);
                }
                return true;

            default:
                await ReplyAsync(Failure(request.Id, $"Unknown request \"{Clean(op, 40)}\"."), cancel).ConfigureAwait(false);
                return true;
        }
    }

    private async Task StartAsync(IpcMessage request)
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            if (request.Config is not { Length: > 0 } config)
            {
                Post(Failure(request.Id, "The start request has no config."));
                return;
            }
            if (_tunnel is not null)
            {
                Post(Failure(request.Id, "This connection's tunnel is already running."));
                return;
            }
            // Another connection's tunnel may be on its way down (the app was
            // restarted, or another user just disconnected): wait for it
            // rather than racing its teardown.
            bool entered;
            try
            {
                entered = await _gate.EnterAsync(_gateWait, _gone.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // The app gave up while this waited its turn: there is nobody
                // to start a tunnel for, and no reason to keep its connection.
                return;
            }
            if (!entered)
            {
                Post(Failure(request.Id, "Another ezvpn session on this PC has the tunnel. Disconnect it there first."));
                return;
            }
            if (_gone.IsCancellationRequested)
            {
                _gate.Exit();
                return;
            }
            _holdsGate = true;

            var name = Clean(request.Name ?? "", 100);
            _log($"connect '{name}': {Describe(config)}");
            // Timed from the moment the core is asked: ezvpn_start returns once
            // the endpoint is online (the relay phase), and CONNECTED follows
            // the dial, handshake, adapter and routes.
            var clock = Stopwatch.StartNew();
            ITunnel tunnel;
            try
            {
                tunnel = await Task.Run(() => _start(config, ev =>
                {
                    // On a library thread, with the core holding a lock
                    // ezvpn_stop waits for: log and queue, never wait.
                    _log($"event {ev.Kind} at {clock.ElapsedMilliseconds} ms"
                        + (ev.Message is null ? "" : $": {ev.Message}"));
                    Post(new IpcMessage { Event = EventName(ev.Kind), Message = ev.Message });
                })).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _holdsGate = false;
                _gate.Exit();
                _log($"connect '{name}' failed: {ex.Message}");
                Post(Failure(request.Id, ex.Message));
                return;
            }
            _log($"ezvpn_start returned at {clock.ElapsedMilliseconds} ms");
            lock (_sync)
            {
                _tunnel = tunnel;
            }
            Post(new IpcMessage { Id = request.Id, Ok = true });
        }
        catch (Exception ex)
        {
            _log($"start request failed: {ex}");
            Post(Failure(request.Id, ex.Message));
        }
        finally
        {
            lock (_sync)
            {
                _starts--;
            }
            UpdateIdle();
            _lifecycle.Release();
            Interlocked.Decrement(ref _queuedLifecycle);
        }
    }

    private async Task StopAsync(IpcMessage request)
    {
        try
        {
            await StopTunnelAsync().ConfigureAwait(false);
            Post(new IpcMessage { Id = request.Id, Ok = true });
        }
        catch (Exception ex)
        {
            _log($"stop request failed: {ex}");
            Post(Failure(request.Id, ex.Message));
        }
        finally
        {
            Interlocked.Decrement(ref _queuedLifecycle);
        }
    }

    /// <summary>
    /// Tear the connection's tunnel down (if it has one) and let the next
    /// connection have the gate. Returns once the teardown is complete.
    /// </summary>
    private async Task StopTunnelAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            ITunnel? tunnel;
            lock (_sync)
            {
                tunnel = _tunnel;
                _tunnel = null;
            }
            if (tunnel is not null)
            {
                var clock = Stopwatch.StartNew();
                try
                {
                    await Task.Run(tunnel.Dispose).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    // Best effort: the OS reclaims volatile routes and the
                    // adapter at the latest when the service process ends.
                    _log($"ezvpn teardown failed: {ex}");
                }
                // A query in flight keeps the session's handle, and ezvpn_stop
                // then runs only when it lets go: the teardown isn't over, and
                // the gate can't be given up, until every query has returned.
                Task queries;
                lock (_sync)
                {
                    queries = _queryWork;
                }
                await queries.ConfigureAwait(false);
                _log($"ezvpn_stop took {clock.ElapsedMilliseconds} ms");
                UpdateIdle();
            }
            if (_holdsGate)
            {
                _holdsGate = false;
                _gate.Exit();
            }
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    /// <summary>
    /// Start the countdown that ends a connection with no tunnel and no start
    /// under way, or stop it when there is one. Called when either changes: a
    /// stop with no tunnel to stop, or a status request, does not restart it.
    /// </summary>
    private void UpdateIdle()
    {
        lock (_sync)
        {
            try
            {
                _idle?.CancelAfter(_tunnel is null && _starts == 0 ? _idleWait : Timeout.InfiniteTimeSpan);
            }
            catch (ObjectDisposedException)
            {
                // The connection is already over.
            }
        }
    }

    /// <summary>Ask the running tunnel for a document; null when there is none or it fails.</summary>
    private string? Query(Func<ITunnel, string?> ask)
    {
        ITunnel? tunnel;
        lock (_sync)
        {
            tunnel = _tunnel;
        }
        if (tunnel is null)
        {
            return null;
        }
        try
        {
            return ask(tunnel);
        }
        catch (Exception ex)
        {
            _log($"tunnel query failed: {ex.Message}");
            return null;
        }
    }

    /// <summary>Queue a reply from the read loop, waiting for room.</summary>
    private ValueTask ReplyAsync(IpcMessage message, CancellationToken cancel) =>
        _outbound.Writer.WriteAsync(message.ToLine(), cancel);

    /// <summary>Queue a message without waiting; dropped when the app isn't reading.</summary>
    private void Post(IpcMessage message) => _outbound.Writer.TryWrite(message.ToLine());

    private async Task WriteLoopAsync()
    {
        try
        {
            await foreach (var line in _outbound.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                await _stream.WriteAsync(line).ConfigureAwait(false);
                await _stream.FlushAsync().ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // The app is gone. Nothing more can be sent: refuse further
            // messages, so a reply waiting for room stops waiting.
            _outbound.Writer.TryComplete();
            while (_outbound.Reader.TryRead(out _))
            {
            }
        }
    }

    private static IpcMessage Failure(long? id, string error) => new() { Id = id, Ok = false, Error = error };

    private static string EventName(EzvpnEventKind kind) => kind switch
    {
        EzvpnEventKind.Connected => IpcMessage.EventConnected,
        EzvpnEventKind.Reconnecting => IpcMessage.EventReconnecting,
        _ => IpcMessage.EventEnded,
    };

    /// <summary>
    /// What a config asks for, for the log: relay count and routes, never the
    /// auth key or the relay token.
    /// </summary>
    internal static string Describe(string configJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(configJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return "unreadable config";
            }
            var relays = root.TryGetProperty("relay_urls", out var urls) && urls.ValueKind == JsonValueKind.Array
                ? urls.GetArrayLength()
                : 0;
            var discoveryOff = root.TryGetProperty("relay_quic_addr_discovery", out var discovery)
                && discovery.ValueKind == JsonValueKind.False;
            return $"{relays} custom relay(s)"
                + (relays > 0 ? $", QUIC address discovery {(discoveryOff ? "off" : "on")}" : "")
                + $", routes [{Strings(root, "routes")}], routes6 [{Strings(root, "routes6")}]";
        }
        catch (JsonException)
        {
            return "unreadable config";
        }
    }

    private static string Strings(JsonElement root, string property)
    {
        if (!root.TryGetProperty(property, out var list) || list.ValueKind != JsonValueKind.Array)
        {
            return "";
        }
        var items = list.EnumerateArray()
            .Where(e => e.ValueKind == JsonValueKind.String)
            .Select(e => Clean(e.GetString() ?? "", 64));
        return Clean(string.Join(", ", items), 400);
    }

    /// <summary>A client's text made safe for one log line: no control characters, bounded.</summary>
    private static string Clean(string text, int max)
    {
        var clean = new StringBuilder(Math.Min(text.Length, max));
        foreach (var c in text)
        {
            if (clean.Length == max)
            {
                clean.Append('…');
                break;
            }
            clean.Append(char.IsControl(c) ? ' ' : c);
        }
        return clean.ToString();
    }
}

using System.Collections.Concurrent;
using Ezvpn.Core.Interop;

namespace Ezvpn.Core.Ipc;

/// <summary>
/// The app's end of one connection to the tunnel service, and the tunnel that
/// connection carries: the unelevated counterpart of
/// <see cref="EzvpnSession"/>. <see cref="StartAsync"/> returns once the core
/// has *started*; state changes then arrive through the event handler, and
/// <see cref="TryGetStatusAsync"/> gives the live details.
/// <see cref="DisposeAsync"/> stops the tunnel and waits for its teardown.
///
/// The service stops the tunnel whenever the connection ends, so one that is
/// lost (the service was stopped, or crashed) is reported as a final
/// <see cref="EzvpnEventKind.Ended"/> event.
/// </summary>
public sealed class ServiceTunnel : IAsyncDisposable
{
    /// <summary>The longest reply line: a status snapshot is capped at 1 MiB, before JSON escaping.</summary>
    public const int MaxReplyBytes = 4 * 1024 * 1024;

    /// <summary>The reason given for a tunnel that ended because the connection was lost.</summary>
    public const string LostMessage =
        "Lost the connection to the ezvpn service, which stops the tunnel. Connect to start it again.";

    private const string SilentMessage = "The ezvpn service did not answer in time.";

    // How long each request waits for its reply: a service that has stopped
    // answering must not hold the app's connect, disconnect or exit for ever.
    // The service answers hello and status at once.
    private static readonly TimeSpan HelloTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan StatusTimeout = TimeSpan.FromSeconds(5);
    // A start can wait 30 s for another connection's tunnel to finish tearing
    // down, then for the core to bring its endpoint online (13 s at most).
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(60);
    // ezvpn_stop waits up to 5 s for the endpoint's close after the teardown;
    // past this the service is taken to be stuck and the pipe is closed, which
    // makes it stop the tunnel on its own.
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(30);
    // The core waits on each custom relay's health request.
    private static readonly TimeSpan ConnPathTimeout = TimeSpan.FromSeconds(30);

    private readonly Stream _stream;
    private readonly Action<EzvpnEvent>? _onEvent;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentDictionary<long, TaskCompletionSource<IpcMessage>> _pending = new();
    private readonly object _sync = new();
    private readonly Task _readLoop;
    private long _lastId;
    private bool _started;
    private bool _lost;
    private bool _closing;

    private ServiceTunnel(Stream stream, Action<EzvpnEvent>? onEvent)
    {
        _stream = stream;
        _onEvent = onEvent;
        _readLoop = Task.Run(ReadLoopAsync);
    }

    /// <summary>
    /// Check that a service speaking this protocol answers on
    /// <paramref name="stream"/> (a fresh connection, closed before returning)
    /// and return its version. Throws <see cref="ServiceUnavailableException"/>.
    /// </summary>
    public static async Task<string> ProbeAsync(Stream stream)
    {
        var connection = new ServiceTunnel(stream, onEvent: null);
        try
        {
            return await connection.HelloAsync().ConfigureAwait(false);
        }
        finally
        {
            await connection.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Start a tunnel over <paramref name="stream"/>, a fresh connection to the
    /// service that the returned tunnel then owns (it is closed on failure).
    /// </summary>
    /// <param name="profileName">For the service's log.</param>
    /// <param name="configJson">The <c>ezvpn_start</c> config (<see cref="EzvpnConfig.Build"/>).</param>
    /// <param name="onEvent">Called on a background thread — possibly before
    /// this method returns — in the order the events happened. It must return
    /// quickly; exceptions it throws are swallowed.</param>
    /// <param name="cancel">Gives the start up: the connection is closed at
    /// once, and the service stops whatever it had begun.</param>
    /// <exception cref="EzvpnException">The core refused to start; the message is its own.</exception>
    /// <exception cref="ServiceUnavailableException">The service can't be used or went away.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancel"/> fired.</exception>
    public static async Task<ServiceTunnel> StartAsync(
        Stream stream, string profileName, string configJson, Action<EzvpnEvent> onEvent,
        CancellationToken cancel = default)
    {
        var tunnel = new ServiceTunnel(stream, onEvent);
        try
        {
            await tunnel.HelloAsync(cancel).ConfigureAwait(false);
            var reply = await tunnel.RequestAsync(
                new IpcMessage { Op = IpcMessage.OpStart, Name = profileName, Config = configJson },
                StartTimeout, cancel).ConfigureAwait(false);
            if (reply.Ok != true)
            {
                throw new EzvpnException(reply.Error is { Length: > 0 } error ? error : "ezvpn_start failed");
            }
            lock (tunnel._sync)
            {
                if (tunnel._lost)
                {
                    throw new ServiceUnavailableException(LostMessage);
                }
                // From here a lost connection is reported as an Ended event.
                tunnel._started = true;
            }
            return tunnel;
        }
        catch
        {
            await tunnel.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Whether the connection to the service is gone, and the tunnel with it.
    /// The <see cref="EzvpnEventKind.Ended"/> event says so as it happens; this
    /// is for a caller that could have missed it.
    /// </summary>
    public bool IsLost
    {
        get
        {
            lock (_sync)
            {
                return _lost;
            }
        }
    }

    /// <summary>The live status, or null if unavailable. Never throws.</summary>
    public async Task<ClientStatus?> TryGetStatusAsync() =>
        ClientStatus.Parse(await TryQueryAsync(IpcMessage.OpStatus, StatusTimeout).ConfigureAwait(false));

    /// <summary>
    /// The connection paths and custom-relay health, or null if unavailable.
    /// The service makes the relays' health requests for it: on demand only.
    /// Never throws.
    /// </summary>
    public async Task<ConnPathSnapshot?> TryGetConnPathAsync() =>
        ConnPathSnapshot.Parse(await TryQueryAsync(IpcMessage.OpConnPath, ConnPathTimeout).ConfigureAwait(false));

    /// <summary>
    /// Stop the tunnel, wait for the service to finish tearing it down, and
    /// close the connection. Never throws; a second call returns at once.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        bool stop;
        lock (_sync)
        {
            if (_closing)
            {
                return;
            }
            _closing = true;
            stop = _started && !_lost;
        }
        if (stop)
        {
            try
            {
                await RequestAsync(new IpcMessage { Op = IpcMessage.OpStop }, StopTimeout).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Closing the pipe below stops the tunnel too.
            }
        }
        try
        {
            await _stream.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
        await _readLoop.ConfigureAwait(false);
    }

    private async Task<string> HelloAsync(CancellationToken cancel = default)
    {
        var reply = await RequestAsync(
            new IpcMessage { Op = IpcMessage.OpHello, Ipc = ServicePipe.ProtocolVersion }, HelloTimeout, cancel)
            .ConfigureAwait(false);
        if (reply.Ok != true)
        {
            throw new ServiceUnavailableException(
                reply.Error is { Length: > 0 } error ? error : "The ezvpn service refused the connection.");
        }
        return reply.Message ?? "";
    }

    private async Task<string?> TryQueryAsync(string op, TimeSpan timeout)
    {
        try
        {
            var reply = await RequestAsync(new IpcMessage { Op = op }, timeout).ConfigureAwait(false);
            return reply.Ok == true ? reply.Json : null;
        }
        catch (ServiceUnavailableException)
        {
            return null;
        }
    }

    /// <summary>
    /// Send a request and return its reply. Throws
    /// <see cref="ServiceUnavailableException"/> when the connection is lost,
    /// or when the request isn't sent and answered within
    /// <paramref name="timeout"/>, and <see cref="OperationCanceledException"/>
    /// when <paramref name="cancel"/> fires. Either way the request stops
    /// there: it is not left waiting to be written.
    /// </summary>
    private async Task<IpcMessage> RequestAsync(IpcMessage request, TimeSpan timeout, CancellationToken cancel = default)
    {
        var id = Interlocked.Increment(ref _lastId);
        request.Id = id;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        deadline.CancelAfter(timeout);
        try
        {
            return await ExchangeAsync(id, request, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex)
        {
            // A reply that still comes is dropped by the read loop.
            _pending.TryRemove(id, out _);
            if (cancel.IsCancellationRequested)
            {
                throw;
            }
            throw new ServiceUnavailableException(SilentMessage, ex);
        }
    }

    private async Task<IpcMessage> ExchangeAsync(long id, IpcMessage request, CancellationToken cancel)
    {
        // Completed by the read loop: never run the caller's continuation on it.
        var reply = new TaskCompletionSource<IpcMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = reply;
        lock (_sync)
        {
            // Registered before the check: a read loop that ends after this
            // fails the request, one that ended before is seen here.
            if (_lost)
            {
                _pending.TryRemove(id, out _);
                throw new ServiceUnavailableException(LostMessage);
            }
        }
        try
        {
            await _writeLock.WaitAsync(cancel).ConfigureAwait(false);
            try
            {
                await _stream.WriteAsync(request.ToLine(), cancel).ConfigureAwait(false);
                await _stream.FlushAsync(cancel).ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _pending.TryRemove(id, out _);
            throw new ServiceUnavailableException(LostMessage, ex);
        }
        return await reply.Task.WaitAsync(cancel).ConfigureAwait(false);
    }

    private async Task ReadLoopAsync()
    {
        try
        {
            var reader = new LineReader(_stream, MaxReplyBytes);
            while (await reader.ReadLineAsync(CancellationToken.None).ConfigureAwait(false) is { } line)
            {
                if (IpcMessage.Parse(line) is not { } message)
                {
                    // Not this protocol: nothing after it can be trusted.
                    break;
                }
                if (message.Event is { } name)
                {
                    if (EventKind(name) is { } kind)
                    {
                        Deliver(new EzvpnEvent(kind, message.Message));
                    }
                }
                else if (message.Id is { } id && _pending.TryRemove(id, out var reply))
                {
                    reply.TrySetResult(message);
                }
            }
        }
        catch (Exception)
        {
            // A broken pipe, or our own dispose: either way the connection is over.
        }

        bool report;
        lock (_sync)
        {
            _lost = true;
            report = _started && !_closing;
        }
        foreach (var id in _pending.Keys)
        {
            if (_pending.TryRemove(id, out var reply))
            {
                reply.TrySetException(new ServiceUnavailableException(LostMessage));
            }
        }
        if (report)
        {
            Deliver(new EzvpnEvent(EzvpnEventKind.Ended, LostMessage));
        }
    }

    private void Deliver(EzvpnEvent ev)
    {
        try
        {
            _onEvent?.Invoke(ev);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"ezvpn event handler failed: {ex}");
        }
    }

    private static EzvpnEventKind? EventKind(string name) => name switch
    {
        IpcMessage.EventReconnecting => EzvpnEventKind.Reconnecting,
        IpcMessage.EventConnected => EzvpnEventKind.Connected,
        IpcMessage.EventEnded => EzvpnEventKind.Ended,
        _ => null,
    };
}

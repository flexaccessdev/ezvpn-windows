using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Reflection;
using Ezvpn.Core.Interop;
using Ezvpn.Core.Ipc;

namespace Ezvpn.Service;

/// <summary>
/// The service itself: listens on the pipe and gives each app connection a
/// <see cref="ServiceConnection"/>, which runs the tunnel in this process
/// through <c>ezvpn.dll</c>. One tunnel at a time (<see cref="TunnelGate"/>);
/// stopping the service tears down whatever is up.
/// </summary>
internal sealed class ServiceRuntime
{
    private static readonly TimeSpan StopBudget = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan ListenRetryDelay = TimeSpan.FromSeconds(1);

    private readonly CancellationTokenSource _stopping = new();
    private readonly TunnelGate _gate = new();
    private readonly ConcurrentDictionary<int, Task> _connections = new();
    private Task _listener = Task.CompletedTask;
    private int _lastConnection;
    private int _stopped;

    /// <summary>The service's version, e.g. "v0.0.25" (the app's: they ship together).</summary>
    public static string Version { get; } = ComputeVersion();

    /// <summary>
    /// Start listening. Throws — after logging why — when the service can't
    /// run at all: a native DLL is missing, or the pipe can't be created.
    /// </summary>
    public void Start()
    {
        // A service starts in System32; the native DLLs are beside the executable.
        Environment.CurrentDirectory = AppContext.BaseDirectory;
        ServiceLog.Start();
        try
        {
            EzvpnSession.EnsureNativeDependencies();
            // The core logs to stderr (honors RUST_LOG), which ServiceLog has
            // just pointed at the log file.
            EzvpnSession.InitLogging();
            ServiceLog.Write(
                "service",
                $"ezvpn service {Version} · protocol {CoreInfo.ProtocolVersion} started (pid {Environment.ProcessId})");
            var first = ServicePipeEndpoint.Listen(ServicePipe.Name);
            _listener = Task.Run(() => ListenAsync(first));
        }
        catch (Exception ex)
        {
            ServiceLog.Write("service", $"start failed: {ex}");
            ServiceLog.Stop();
            throw;
        }
    }

    /// <summary>
    /// Stop accepting connections, tear down the tunnel that is up, and flush
    /// the log. Safe to call more than once.
    /// </summary>
    public void Stop()
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0)
        {
            return;
        }
        ServiceLog.Write("service", "stopping");
        _stopping.Cancel();
        try
        {
            if (!_listener.Wait(StopBudget))
            {
                ServiceLog.Write("service", "a tunnel teardown did not finish in time");
            }
        }
        catch (Exception ex)
        {
            ServiceLog.Write("service", $"stop failed: {ex}");
        }
        ServiceLog.Stop();
    }

    private async Task ListenAsync(NamedPipeServerStream? pipe)
    {
        var cancel = _stopping.Token;
        while (!cancel.IsCancellationRequested)
        {
            if (pipe is null)
            {
                try
                {
                    pipe = ServicePipeEndpoint.Listen(ServicePipe.Name);
                }
                catch (Exception ex)
                {
                    ServiceLog.Write("service", $"cannot listen on the pipe: {ex.Message}");
                    try
                    {
                        await Task.Delay(ListenRetryDelay, cancel).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    continue;
                }
            }

            try
            {
                await pipe.WaitForConnectionAsync(cancel).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                // The app was gone again before the accept: listen afresh.
                ServiceLog.Write("service", $"accept failed: {ex.Message}");
                await pipe.DisposeAsync().ConfigureAwait(false);
                pipe = null;
                continue;
            }

            // Serve this one on its own task and listen for the next at once.
            var connected = pipe;
            pipe = null;
            var id = Interlocked.Increment(ref _lastConnection);
            _connections[id] = Task.Run(() => ServeAsync(id, connected, cancel));
        }

        if (pipe is not null)
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
        }
        // Each connection tears its tunnel down on cancellation.
        await Task.WhenAll(_connections.Values).ConfigureAwait(false);
    }

    private async Task ServeAsync(int id, NamedPipeServerStream pipe, CancellationToken cancel)
    {
        try
        {
            await using (pipe.ConfigureAwait(false))
            {
                var connection = new ServiceConnection(
                    pipe, EzvpnSession.Start, _gate, Version, line => ServiceLog.Write("service", line));
                await connection.RunAsync(cancel).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            ServiceLog.Write("service", $"connection {id} failed: {ex}");
        }
        finally
        {
            _connections.TryRemove(id, out _);
        }
    }

    private static string ComputeVersion()
    {
        var assembly = Assembly.GetExecutingAssembly();
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        // Trim any build metadata ("+<commit>").
        var version = informational is { Length: > 0 }
            ? informational.Split('+', 2)[0]
            : assembly.GetName().Version?.ToString() ?? "0.0.0";
        return "v" + version;
    }
}

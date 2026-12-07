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

    // Far more than the app opens (one per tunnel, one per check), and few
    // enough that a program opening connections it never uses cannot grow the
    // service's memory and handles without bound.
    private const int MaxConnections = 16;

    private readonly CancellationTokenSource _stopping = new();
    private readonly TunnelGate _gate = new();
    private readonly ConcurrentDictionary<int, Task> _connections = new();
    // One per pipe instance, listening or connected.
    private readonly SemaphoreSlim _slots = new(MaxConnections, MaxConnections);
    private Task _listener = Task.CompletedTask;
    private int _lastConnection;
    private int _stopped;

    /// <summary>The service's version, e.g. "v0.0.25" (the app's: they ship together).</summary>
    public static string Version { get; } = ComputeVersion();

    /// <summary>
    /// Start listening. Throws when the service can't run at all: its data
    /// directory can't be made its own (nothing is logged then: the log goes
    /// there), a native DLL is missing, or the pipe can't be created (logged).
    /// </summary>
    public void Start()
    {
        // A service starts in System32; the native DLLs are beside the executable.
        Environment.CurrentDirectory = AppContext.BaseDirectory;
        // First, and not optional: the core keeps its lock files there (told
        // so just below; by default it would use the command-line client's
        // directory), so no tunnel may start in a directory someone else made.
        var tookOver = ServiceDataDirectory.Secure();
        Environment.SetEnvironmentVariable(
            ServiceDataDirectory.RuntimeDirectoryVariable, ServiceDataDirectory.FullPath);
        // The log is best effort from here.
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
            if (tookOver)
            {
                ServiceLog.Write(
                    "service",
                    $"{ServiceDataDirectory.FullPath} was there already, made by someone else: took it over (what was in it is left as it was)");
            }
            _slots.Wait();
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

    // `pipe` comes with its slot taken.
    private async Task ListenAsync(NamedPipeServerStream? pipe)
    {
        var cancel = _stopping.Token;
        var hasSlot = pipe is not null;
        while (!cancel.IsCancellationRequested)
        {
            if (pipe is null)
            {
                try
                {
                    if (!hasSlot)
                    {
                        // At the limit nothing listens until a connection
                        // ends: the app waits its few seconds for the pipe,
                        // then reports the service as unavailable.
                        await _slots.WaitAsync(cancel).ConfigureAwait(false);
                        hasSlot = true;
                    }
                    pipe = ServicePipeEndpoint.Listen(ServicePipe.Name);
                }
                catch (OperationCanceledException)
                {
                    break;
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

            // Serve this one on its own task, which gives the slot back, and
            // listen for the next.
            var connected = pipe;
            pipe = null;
            hasSlot = false;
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
            _slots.Release();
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

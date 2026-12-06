namespace Ezvpn.Core.Ipc;

/// <summary>
/// The names the app and its tunnel service agree on. The service
/// (<c>Ezvpn.Service.exe</c>, LocalSystem) owns the tunnel; the unelevated app
/// drives it over the pipe.
/// </summary>
public static class ServicePipe
{
    /// <summary>The Windows service's name (<c>sc query EzvpnService</c>).</summary>
    public const string ServiceName = "EzvpnService";

    /// <summary>The service's executable, beside the app's.</summary>
    public const string ServiceExeName = "Ezvpn.Service.exe";

    /// <summary>
    /// The pipe, <c>\\.\pipe\ProtectedPrefix\Administrators\ezvpn\service</c>.
    /// Windows lets only administrators and services create a name under
    /// <c>ProtectedPrefix\Administrators</c>, so an unprivileged process can
    /// never take the name first and be handed the auth keys the app sends
    /// (Tailscale's pipe sits under the same prefix for the same reason).
    /// </summary>
    public const string Name = @"ProtectedPrefix\Administrators\ezvpn\service";

    /// <summary>
    /// The version of the line protocol below. The two ends ship in one
    /// directory and so always match; an app talking to a service left over
    /// from another build is told so instead of failing on a field.
    /// </summary>
    public const int ProtocolVersion = 1;
}

/// <summary>
/// The service can't be reached: not installed, not running, not allowed, or
/// the connection to it was lost. The message says which.
/// </summary>
public sealed class ServiceUnavailableException : Exception
{
    public ServiceUnavailableException(string message, Exception? inner = null) : base(message, inner)
    {
    }
}

/// <summary>
/// A started tunnel, as the service holds it: <see cref="Interop.EzvpnSession"/>
/// in the service, a fake in the tests. Disposing it stops the tunnel and waits
/// for the teardown.
/// </summary>
public interface ITunnel : IDisposable
{
    /// <summary>The status JSON (<c>ezvpn_status</c>), or null if unavailable.</summary>
    string? TryGetStatusJson();

    /// <summary>The connection-path JSON (<c>ezvpn_conn_path</c>), or null if unavailable. Blocks on the relays' health requests.</summary>
    string? TryGetConnPathJson();
}

/// <summary>
/// Starts a tunnel from an <c>ezvpn_start</c> config, blocking until it has
/// started; throws with the core's message when it can't. Events arrive on a
/// library thread until the tunnel is disposed.
/// </summary>
public delegate ITunnel TunnelStarter(string configJson, Action<Interop.EzvpnEvent> onEvent);

using System.ComponentModel;
using System.Diagnostics;
using Ezvpn.Core.Interop;
using Ezvpn.Core.Ipc;

namespace Ezvpn.App.Services;

/// <summary>
/// The app's way to the tunnel service (<c>Ezvpn.Service.exe</c>, LocalSystem),
/// which runs the tunnel for it: the app itself is never elevated. The MSI
/// installs and starts the service; a copy of the app run without the MSI (a
/// development build) installs its own through <see cref="SetUpAsync"/>, which
/// copies it to a folder only administrators can change.
/// </summary>
public static class TunnelService
{
    // A running service answers at once; this is how long to wait for one
    // that is still starting (right after setup, or early in a boot).
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(1);

    private const int ErrorCancelled = 1223;

    /// <summary>The service executable, beside the app's.</summary>
    public static string ExePath { get; } = Path.Combine(AppContext.BaseDirectory, ServicePipe.ServiceExeName);

    /// <summary>
    /// Start a tunnel in the service. See <see cref="ServiceTunnel.StartAsync"/>
    /// for the events, what it throws and what <paramref name="cancel"/> does.
    /// </summary>
    public static async Task<ServiceTunnel> StartAsync(
        string profileName, string configJson, Action<EzvpnEvent> onEvent, CancellationToken cancel)
    {
        var pipe = await ServicePipeEndpoint.ConnectAsync(ServicePipe.Name, ConnectTimeout, cancel).ConfigureAwait(false);
        return await ServiceTunnel.StartAsync(pipe, profileName, configJson, onEvent, cancel).ConfigureAwait(false);
    }

    /// <summary>
    /// Why the service can't be used right now, or null when it answers,
    /// speaks this app's protocol and is this app's version. (The MSI installs
    /// the two together. A development build set up by hand keeps its service
    /// until it is set up again, and a rebuild keeps the version, so this
    /// can't tell a stale one: <c>Ezvpn.Service.exe install</c> replaces it.)
    /// </summary>
    public static async Task<string?> CheckAsync()
    {
        try
        {
            var pipe = await ServicePipeEndpoint.ConnectAsync(ServicePipe.Name, ProbeTimeout).ConfigureAwait(false);
            var version = await ServiceTunnel.ProbeAsync(pipe).ConfigureAwait(false);
            return version == AppInfo.Version
                ? null
                : $"The ezvpn service is {version} and this app is {AppInfo.Version}. Set up the service again to match.";
        }
        catch (ServiceUnavailableException ex)
        {
            return ex.Message;
        }
    }

    /// <summary>
    /// Install and start the service from the copy beside the app, elevated:
    /// Windows asks for administrator approval once. Returns null on success,
    /// or what went wrong (including the prompt being declined).
    /// </summary>
    public static async Task<string?> SetUpAsync()
    {
        if (!File.Exists(ExePath))
        {
            return $"{ServicePipe.ServiceExeName} is missing from {AppContext.BaseDirectory}. Reinstall ezvpn.";
        }
        try
        {
            using var process = Process.Start(new ProcessStartInfo(ExePath, "install")
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
            });
            if (process is null)
            {
                return "Windows did not start the service setup.";
            }
            await process.WaitForExitAsync().ConfigureAwait(false);
            if (process.ExitCode != 0)
            {
                return $"Setting up the service failed (error {process.ExitCode}). "
                    + $"To see why, run \"{ExePath}\" install from an administrator terminal.";
            }
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
        {
            return "Setting up the service needs administrator approval, which was declined.";
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            return $"Setting up the service failed: {ex.Message}";
        }
        return await CheckAsync().ConfigureAwait(false);
    }
}

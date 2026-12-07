using System.ServiceProcess;
using Ezvpn.Core.Ipc;

namespace Ezvpn.Service;

/// <summary>
/// The tunnel service's entry point. Started by the Service Control Manager
/// with no arguments; the rest are for setting it up without the MSI
/// (a development build) and for debugging.
/// </summary>
internal static class Program
{
    private static int Main(string[] args)
    {
        switch (args.Length == 0 ? "" : args[0].ToLowerInvariant())
        {
            case "":
                // Returns when the service stops. Outside the Service Control
                // Manager it fails at once and says so.
                ServiceBase.Run(new TunnelWindowsService());
                return 0;
            case "install":
                return ServiceInstaller.Install();
            case "uninstall":
                return ServiceInstaller.Uninstall();
            case "run":
                return RunInConsole();
            default:
                Console.WriteLine(
                    $"""
                    {ServicePipe.ServiceExeName} — the ezvpn tunnel service ({ServiceRuntime.Version})

                      install     copy this build to {ServiceInstaller.InstallDirectory}, register the copy as the {ServicePipe.ServiceName} service and start it (administrator)
                      uninstall   stop the service and remove it and that copy (administrator)
                      run         serve from this console instead of as a service (administrator), until Ctrl+C

                    With no argument it runs as the service, which only the Service Control Manager can start.
                    """);
                return 2;
        }
    }

    private static int RunInConsole()
    {
        var runtime = new ServiceRuntime();
        try
        {
            runtime.Start();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"The service could not start: {ex.Message}");
            return 1;
        }
        // stderr now goes to the log, so talk on stdout.
        Console.WriteLine($"ezvpn service running in this console; log: {ServiceLog.FilePath}. Ctrl+C stops it.");
        using var stop = new ManualResetEventSlim();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            stop.Set();
        };
        stop.Wait();
        runtime.Stop();
        return 0;
    }
}

/// <summary>The Windows service wrapper around <see cref="ServiceRuntime"/>.</summary>
internal sealed class TunnelWindowsService : ServiceBase
{
    // A tunnel's teardown can take several seconds (ezvpn_stop waits up to 5 s
    // for the endpoint's close); tell the Service Control Manager to expect it.
    private const int StopHintMs = 30_000;

    private readonly ServiceRuntime _runtime = new();

    public TunnelWindowsService()
    {
        ServiceName = ServicePipe.ServiceName;
        CanStop = true;
        CanShutdown = true;
        // The service keeps its own log; no event-log source to register.
        AutoLog = false;
    }

    protected override void OnStart(string[] args) => _runtime.Start();

    protected override void OnStop()
    {
        RequestAdditionalTime(StopHintMs);
        _runtime.Stop();
    }

    protected override void OnShutdown() => _runtime.Stop();
}

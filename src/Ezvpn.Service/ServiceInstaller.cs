using System.Diagnostics;
using System.ServiceProcess;
using Ezvpn.Core.Ipc;

namespace Ezvpn.Service;

/// <summary>
/// Registers this executable as the tunnel service, for a copy of the app the
/// MSI didn't install (the MSI registers the service itself): the app's
/// "Set up service" runs <c>Ezvpn.Service.exe install</c> elevated — the one
/// administrator prompt, once. Drives <c>sc.exe</c>, so what it does is what
/// an administrator would type.
///
/// The service runs as LocalSystem from wherever this file is, so a copy in a
/// folder other users can write to hands them the machine: keep a portable
/// copy somewhere only administrators can change.
/// </summary>
internal static class ServiceInstaller
{
    private const string DisplayName = "ezvpn tunnel service";
    private const string Description =
        "Runs the VPN tunnel for the ezvpn app: creates the network adapter and the routes when the app connects.";

    private const int ErrorAccessDenied = 5;
    private const int ErrorServiceAlreadyRunning = 1056;
    private const int ErrorServiceDoesNotExist = 1060;

    private static readonly TimeSpan StateTimeout = TimeSpan.FromSeconds(40);

    /// <summary>
    /// Create the service (or point an existing one at this executable) and
    /// start it. Returns 0, or the Windows error code that stopped it.
    /// </summary>
    public static int Install()
    {
        if (Environment.ProcessPath is not { } exe)
        {
            Console.WriteLine("Cannot tell where this executable is.");
            return 1;
        }
        // The service's command line: quoted, since the path may have spaces.
        var binPath = $"\"{exe}\"";

        int code;
        if (Sc(out _, "query", ServicePipe.ServiceName) == ErrorServiceDoesNotExist)
        {
            code = Sc(out var output, "create", ServicePipe.ServiceName,
                "binPath=", binPath, "start=", "auto", "DisplayName=", DisplayName);
            if (code != 0)
            {
                return Fail("create the service", code, output);
            }
        }
        else
        {
            // Already there (an earlier copy, or the MSI's): stop it so the
            // next start runs this executable.
            StopAndWait();
            code = Sc(out var output, "config", ServicePipe.ServiceName,
                "binPath=", binPath, "start=", "auto", "DisplayName=", DisplayName);
            if (code != 0)
            {
                return Fail("update the service", code, output);
            }
        }

        Sc(out _, "description", ServicePipe.ServiceName, Description);
        // Restart after a crash (the core aborts the process on a panic), so
        // the next Connect finds the service again.
        Sc(out _, "failure", ServicePipe.ServiceName,
            "reset=", "86400", "actions=", "restart/5000/restart/5000/restart/60000");

        code = Sc(out var startOutput, "start", ServicePipe.ServiceName);
        if (code != 0 && code != ErrorServiceAlreadyRunning)
        {
            return Fail("start the service", code, startOutput);
        }
        try
        {
            using var service = new ServiceController(ServicePipe.ServiceName);
            service.WaitForStatus(ServiceControllerStatus.Running, StateTimeout);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"The service was registered but did not start: {ex.Message}");
            Console.WriteLine($"Its log is {ServiceLog.FilePath}.");
            return 1;
        }

        Console.WriteLine($"{ServicePipe.ServiceName} is installed and running ({exe}).");
        return 0;
    }

    /// <summary>Stop the service and remove it. Returns 0 (also when there is none), or the Windows error code.</summary>
    public static int Uninstall()
    {
        if (Sc(out _, "query", ServicePipe.ServiceName) == ErrorServiceDoesNotExist)
        {
            Console.WriteLine($"{ServicePipe.ServiceName} is not installed.");
            return 0;
        }
        StopAndWait();
        var code = Sc(out var output, "delete", ServicePipe.ServiceName);
        if (code != 0)
        {
            return Fail("remove the service", code, output);
        }
        Console.WriteLine($"{ServicePipe.ServiceName} is removed.");
        return 0;
    }

    private static void StopAndWait()
    {
        try
        {
            using var service = new ServiceController(ServicePipe.ServiceName);
            if (service.Status == ServiceControllerStatus.Stopped)
            {
                return;
            }
            if (service.Status != ServiceControllerStatus.StopPending)
            {
                service.Stop();
            }
            service.WaitForStatus(ServiceControllerStatus.Stopped, StateTimeout);
        }
        catch (Exception ex)
        {
            // The step that follows reports what it then can't do.
            Console.WriteLine($"Could not stop the service: {ex.Message}");
        }
    }

    private static int Fail(string step, int code, string output)
    {
        Console.WriteLine($"Could not {step} (error {code}).");
        if (output.Length > 0)
        {
            Console.WriteLine(output);
        }
        if (code == ErrorAccessDenied)
        {
            Console.WriteLine("Run this from an administrator terminal.");
        }
        return code;
    }

    /// <summary>Run <c>sc.exe</c> from System32 (never from PATH) and return its exit code — a Windows error code.</summary>
    private static int Sc(out string output, params string[] arguments)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "sc.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }
        using var process = Process.Start(start)
            ?? throw new InvalidOperationException("sc.exe did not start.");
        output = process.StandardOutput.ReadToEnd().Trim();
        process.WaitForExit();
        return process.ExitCode;
    }
}

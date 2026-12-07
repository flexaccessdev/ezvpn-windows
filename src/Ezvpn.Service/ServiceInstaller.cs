using System.Diagnostics;
using System.ServiceProcess;
using Ezvpn.Core.Ipc;

namespace Ezvpn.Service;

/// <summary>
/// Installs the tunnel service for a copy of the app the MSI didn't install (a
/// development build; the MSI registers the service itself): the app's
/// "Set up service" runs <c>Ezvpn.Service.exe install</c> elevated — the one
/// administrator prompt, once. Drives <c>sc.exe</c>, so the registration is
/// what an administrator would type.
///
/// The service runs as LocalSystem, and the folder this copy is in may be one
/// its user can write to, which would hand them the machine. So the service is
/// never registered where it is found: everything beside this executable is
/// copied to <see cref="InstallDirectory"/>, which only administrators can
/// change, and the service runs from that copy. A newer build of the app has to
/// be set up again to replace it.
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
    /// Where the service is copied to and runs from. Under Program Files a new
    /// directory can be changed only by administrators and the system.
    /// </summary>
    public static string InstallDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "ezvpn-service");

    /// <summary>
    /// Copy this build to <see cref="InstallDirectory"/>, create the service
    /// (or point an existing one at the copy) and start it. Returns 0, or the
    /// Windows error code that stopped it.
    /// </summary>
    public static int Install()
    {
        var exists = Sc(out _, "query", ServicePipe.ServiceName) != ErrorServiceDoesNotExist;
        if (exists)
        {
            // Already there (an earlier copy, or the MSI's): stop it, which
            // also lets go of an earlier copy's files.
            StopAndWait();
        }

        string exe;
        try
        {
            exe = Stage();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine($"Could not copy the service to {InstallDirectory}: {ex.Message}");
            if (ex is UnauthorizedAccessException)
            {
                Console.WriteLine("Run this from an administrator terminal.");
                return ErrorAccessDenied;
            }
            return 1;
        }
        // The service's command line: quoted, since the path has spaces.
        var binPath = $"\"{exe}\"";

        int code;
        if (!exists)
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
            Console.WriteLine($"Its log is {ServiceLog.FilePath}; \"{exe}\" run shows why it can't start.");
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
        try
        {
            RemoveInstallDirectory();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Run from the copy itself, say: its own files are in use.
            Console.WriteLine($"Could not remove {InstallDirectory}: {ex.Message}");
        }
        return 0;
    }

    /// <summary>
    /// Replace <see cref="InstallDirectory"/> with a copy of the directory this
    /// executable is in, and return the copy's service executable.
    /// </summary>
    private static string Stage()
    {
        var source = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        var exe = Path.Combine(InstallDirectory, ServicePipe.ServiceExeName);
        if (string.Equals(source, InstallDirectory, StringComparison.OrdinalIgnoreCase))
        {
            // Run from the copy: it is what there is to register.
            return exe;
        }
        RemoveInstallDirectory();
        CopyDirectory(new DirectoryInfo(source), InstallDirectory);
        return exe;
    }

    private static void RemoveInstallDirectory()
    {
        var directory = new DirectoryInfo(InstallDirectory);
        if (!directory.Exists)
        {
            return;
        }
        if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            throw new IOException($"{InstallDirectory} is a link; refusing to use it.");
        }
        directory.Delete(recursive: true);
    }

    // Each file is created anew, so it takes the target's access (which only
    // administrators can change), never the source's.
    private static void CopyDirectory(DirectoryInfo source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var entry in source.EnumerateFileSystemInfos())
        {
            if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                // A build has no links. One planted here would have this
                // administrator copy out a file its author cannot read.
                continue;
            }
            var destination = Path.Combine(target, entry.Name);
            if (entry is DirectoryInfo child)
            {
                CopyDirectory(child, destination);
            }
            else if (entry is FileInfo file)
            {
                file.CopyTo(destination);
            }
        }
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

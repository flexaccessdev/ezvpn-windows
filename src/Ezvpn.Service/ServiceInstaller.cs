using System.Diagnostics;
using System.ServiceProcess;
using Ezvpn.Core.Ipc;
using Microsoft.Win32;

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
    ///
    /// A service that is already installed keeps running until the new copy is
    /// complete, and what it ran from is kept until the new one has started:
    /// if it doesn't, the earlier one is put back and started.
    /// </summary>
    public static int Install()
    {
        var source = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        // Run from the copy itself: it is what there is to register.
        var inPlace = string.Equals(source, InstallDirectory, StringComparison.OrdinalIgnoreCase);
        var incoming = InstallDirectory + ".new";
        var previous = InstallDirectory + ".old";
        var exe = Path.Combine(InstallDirectory, ServicePipe.ServiceExeName);

        // What the service ran before this (an earlier copy, or the MSI's),
        // once it has been stopped: null while there is nothing to put back.
        string? commandBefore = null;
        var movedAside = false;
        var exists = false;
        try
        {
            if (!inPlace)
            {
                RemoveDirectory(incoming);
                CopyDirectory(new DirectoryInfo(source), incoming);
            }
            exists = Sc(out _, "query", ServicePipe.ServiceName) != ErrorServiceDoesNotExist;
            if (exists)
            {
                commandBefore = CommandLine();
                // Stopping it also lets go of an earlier copy's files.
                StopAndWait();
            }
            if (!inPlace)
            {
                RemoveDirectory(previous);
                if (Directory.Exists(InstallDirectory))
                {
                    Directory.Move(InstallDirectory, previous);
                    movedAside = true;
                }
                Directory.Move(incoming, InstallDirectory);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine($"Could not copy the service to {InstallDirectory}: {ex.Message}");
            Restore(movedAside ? previous : null, commandBefore);
            TryRemoveDirectory(incoming);
            if (ex is UnauthorizedAccessException)
            {
                Console.WriteLine("Run this from an administrator terminal.");
                return ErrorAccessDenied;
            }
            return 1;
        }

        var code = Register(exe, exists);
        if (code == 0)
        {
            code = StartAndWait(exe);
        }
        if (code != 0)
        {
            Restore(movedAside ? previous : null, commandBefore);
            return code;
        }
        TryRemoveDirectory(previous);
        Console.WriteLine($"{ServicePipe.ServiceName} is installed and running ({exe}).");
        return 0;
    }

    private static int Register(string exe, bool exists)
    {
        // The service's command line: quoted, since the path has spaces.
        var binPath = $"\"{exe}\"";
        var code = Sc(out var output, exists ? "config" : "create", ServicePipe.ServiceName,
            "binPath=", binPath, "start=", "auto", "DisplayName=", DisplayName);
        if (code != 0)
        {
            return Fail(exists ? "update the service" : "create the service", code, output);
        }
        Sc(out _, "description", ServicePipe.ServiceName, Description);
        // Restart after a crash (the core aborts the process on a panic), so
        // the next Connect finds the service again.
        Sc(out _, "failure", ServicePipe.ServiceName,
            "reset=", "86400", "actions=", "restart/5000/restart/5000/restart/60000");
        return 0;
    }

    private static int StartAndWait(string exe)
    {
        var code = Sc(out var output, "start", ServicePipe.ServiceName);
        if (code != 0 && code != ErrorServiceAlreadyRunning)
        {
            return Fail("start the service", code, output);
        }
        try
        {
            using var service = new ServiceController(ServicePipe.ServiceName);
            service.WaitForStatus(ServiceControllerStatus.Running, StateTimeout);
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"The service was registered but did not start: {ex.Message}");
            Console.WriteLine($"Its log is {ServiceLog.FilePath}; \"{exe}\" run shows why it can't start.");
            return 1;
        }
    }

    /// <summary>The command line the service is registered with, as Windows stores it.</summary>
    private static string? CommandLine() => Registry.GetValue(
        $@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\{ServicePipe.ServiceName}", "ImagePath", null) as string;

    // The new copy could not be put in place or did not start: have the
    // service that was stopped for it run again, from the copy that was moved
    // aside (if one was) and with the command line it had.
    private static void Restore(string? movedAside, string? commandBefore)
    {
        if (commandBefore is null)
        {
            // Nothing was stopped: there was no service, or it still runs.
            return;
        }
        try
        {
            StopAndWait();
            if (movedAside is not null)
            {
                RemoveDirectory(InstallDirectory);
                Directory.Move(movedAside, InstallDirectory);
            }
            Sc(out _, "config", ServicePipe.ServiceName, "binPath=", commandBefore);
            Sc(out _, "start", ServicePipe.ServiceName);
            Console.WriteLine("The service that was installed before is back in place.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine($"Could not put the earlier service back (it is in {movedAside}): {ex.Message}");
        }
    }

    /// <summary>Stop the service and remove it. Returns 0 (also when there is none), or the Windows error code.</summary>
    public static int Uninstall()
    {
        if (Sc(out _, "query", ServicePipe.ServiceName) == ErrorServiceDoesNotExist)
        {
            Console.WriteLine($"{ServicePipe.ServiceName} is not installed.");
        }
        else
        {
            StopAndWait();
            var code = Sc(out var output, "delete", ServicePipe.ServiceName);
            if (code != 0)
            {
                return Fail("remove the service", code, output);
            }
            Console.WriteLine($"{ServicePipe.ServiceName} is removed.");
        }
        // Also when the service itself is gone already (the MSI's uninstall
        // removes it): a copy made here would otherwise stay for good.
        TryRemoveDirectory(InstallDirectory);
        TryRemoveDirectory(InstallDirectory + ".new");
        TryRemoveDirectory(InstallDirectory + ".old");
        return 0;
    }

    private static void TryRemoveDirectory(string path)
    {
        try
        {
            RemoveDirectory(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Run from the copy itself, say: its own files are in use.
            Console.WriteLine($"Could not remove {path}: {ex.Message}");
        }
    }

    private static void RemoveDirectory(string path)
    {
        var directory = new DirectoryInfo(path);
        if (!directory.Exists)
        {
            return;
        }
        if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            throw new IOException($"{path} is a link; refusing to use it.");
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

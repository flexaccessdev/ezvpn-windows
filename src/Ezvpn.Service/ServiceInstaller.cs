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
    private const int ErrorSharingViolation = 32;
    private const int ErrorServiceRequestTimeout = 1053;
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
    /// if it doesn't, the earlier one is put back as it was.
    /// </summary>
    public static int Install() => Exclusively(InstallLocked);

    /// <summary>Stop the service and remove it. Returns 0 (also when there is none), or the Windows error code.</summary>
    public static int Uninstall() => Exclusively(UninstallLocked);

    // Two setups at once would move each other's directories about. What they
    // contend for is a file where only administrators can make one, so no
    // other user can hold it against them.
    private static int Exclusively(Func<int> setup)
    {
        FileStream held;
        try
        {
            held = new FileStream(InstallDirectory + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite,
                FileShare.None, bufferSize: 1, FileOptions.DeleteOnClose);
        }
        catch (UnauthorizedAccessException)
        {
            Console.WriteLine("Run this from an administrator terminal.");
            return ErrorAccessDenied;
        }
        catch (IOException)
        {
            Console.WriteLine("Another setup of the ezvpn service is running. Try again when it has finished.");
            return ErrorSharingViolation;
        }
        using (held)
        {
            return setup();
        }
    }

    private static int InstallLocked()
    {
        var source = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        // Run from the copy itself: it is what there is to register.
        var inPlace = string.Equals(source, InstallDirectory, StringComparison.OrdinalIgnoreCase);
        var incoming = InstallDirectory + ".new";
        var previous = InstallDirectory + ".old";
        var exe = Path.Combine(InstallDirectory, ServicePipe.ServiceExeName);

        // The service as it was before this (an earlier copy, or the MSI's),
        // once it has been stopped: null while there is nothing to put back.
        Registration? earlier = null;
        var movedAside = false;
        var exists = false;
        try
        {
            if (!inPlace)
            {
                // A setup that was cut short between moving the installed
                // copy aside and moving the new one in left the only working
                // copy there. Put it back before anything is cleared.
                if (!Directory.Exists(InstallDirectory) && Directory.Exists(previous))
                {
                    Directory.Move(previous, InstallDirectory);
                }
                RemoveDirectory(incoming);
                CopyDirectory(new DirectoryInfo(source), incoming);
            }
            exists = Sc(out _, "query", ServicePipe.ServiceName) != ErrorServiceDoesNotExist;
            if (exists)
            {
                // As it is now: whether it was running has to be seen first.
                var registration = Registration.Read();
                // Stopping it also lets go of an earlier copy's files. While
                // it can't be seen to have stopped, its process may still be
                // the one serving, whatever is registered or started after:
                // neither its files nor its registration are changed.
                if (!StopAndWait())
                {
                    Console.WriteLine(
                        $"Its files and registration were not changed. Stop the service (sc stop {ServicePipe.ServiceName}) and run this again.");
                    TryRemoveDirectory(incoming);
                    return ErrorServiceRequestTimeout;
                }
                earlier = registration;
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
            Restore(movedAside ? previous : null, earlier);
            TryRemoveDirectory(incoming);
            if (ex is UnauthorizedAccessException)
            {
                Console.WriteLine("Run this from an administrator terminal.");
                return ErrorAccessDenied;
            }
            return 1;
        }

        // The service's command line: quoted, since the path has spaces. An
        // existing service gets no more than this until the new copy runs:
        // these two are what Restore puts back.
        var binPath = $"\"{exe}\"";
        var code = exists
            ? Sc(out var output, "config", ServicePipe.ServiceName, "binPath=", binPath, "start=", "auto")
            : Sc(out output, "create", ServicePipe.ServiceName, "binPath=", binPath, "start=", "auto",
                "DisplayName=", DisplayName);
        if (code != 0)
        {
            Fail(exists ? "update the service" : "create the service", code, output);
            Restore(movedAside ? previous : null, earlier);
            return code;
        }
        code = StartAndWait();
        if (code != 0)
        {
            Console.WriteLine($"Its log is {ServiceLog.FilePath}; \"{exe}\" run shows why it can't start.");
            Restore(movedAside ? previous : null, earlier);
            return code;
        }

        Sc(out _, "config", ServicePipe.ServiceName, "DisplayName=", DisplayName);
        Sc(out _, "description", ServicePipe.ServiceName, Description);
        // Restart after a crash (the core aborts the process on a panic), so
        // the next Connect finds the service again.
        Sc(out _, "failure", ServicePipe.ServiceName,
            "reset=", "86400", "actions=", "restart/5000/restart/5000/restart/60000");
        TryRemoveDirectory(previous);
        Console.WriteLine($"{ServicePipe.ServiceName} is installed and running ({exe}).");
        return 0;
    }

    /// <summary>Start the service and wait until it runs. Returns 0, or what stopped it (and says so).</summary>
    private static int StartAndWait()
    {
        // Its callers have seen the service stopped: "already running" is a
        // failure too, since what runs then is not known to be what was just
        // registered.
        var code = Sc(out var output, "start", ServicePipe.ServiceName);
        if (code != 0)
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
            Console.WriteLine($"The service did not start: {ex.Message}");
            return 1;
        }
    }

    /// <summary>What setup changes of a service that is already there, before the new copy has run.</summary>
    private sealed record Registration(string CommandLine, string StartType, bool WasRunning)
    {
        public static Registration? Read()
        {
            var key = $@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\{ServicePipe.ServiceName}";
            if (Registry.GetValue(key, "ImagePath", null) is not string commandLine)
            {
                return null;
            }
            // As sc.exe names them.
            var startType = Registry.GetValue(key, "Start", null) switch
            {
                3 => "demand",
                4 => "disabled",
                _ => Registry.GetValue(key, "DelayedAutostart", null) is 1 ? "delayed-auto" : "auto",
            };
            bool running;
            try
            {
                using var service = new ServiceController(ServicePipe.ServiceName);
                running = service.Status is ServiceControllerStatus.Running or ServiceControllerStatus.StartPending;
            }
            catch (Exception)
            {
                running = false;
            }
            return new Registration(commandLine, startType, running);
        }
    }

    // The new copy could not be put in place or did not start: put the
    // service that was stopped for it back as it was — the copy that was
    // moved aside (if one was), its command line and start type — and start
    // it if it was running. Says what came of it, never more than that.
    private static void Restore(string? movedAside, Registration? earlier)
    {
        if (earlier is null)
        {
            // Nothing was stopped: there was no service, or it still runs.
            return;
        }
        if (!StopAndWait())
        {
            Console.WriteLine("Could not put the earlier service back"
                + (movedAside is null ? "." : $" (it is in {movedAside})."));
            return;
        }
        try
        {
            if (movedAside is not null)
            {
                RemoveDirectory(InstallDirectory);
                Directory.Move(movedAside, InstallDirectory);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine($"Could not put the earlier service back (it is in {movedAside}): {ex.Message}");
            return;
        }
        var code = Sc(out var output, "config", ServicePipe.ServiceName,
            "binPath=", earlier.CommandLine, "start=", earlier.StartType);
        if (code != 0)
        {
            Fail("put the earlier service's registration back", code, output);
            return;
        }
        if (!earlier.WasRunning)
        {
            Console.WriteLine("The service that was installed before is back in place (it was not running, and is not).");
        }
        else if (StartAndWait() == 0)
        {
            Console.WriteLine("The service that was installed before is back in place and running.");
        }
        else
        {
            Console.WriteLine("The service that was installed before is back in place, but is not running.");
        }
    }

    private static int UninstallLocked()
    {
        if (Sc(out _, "query", ServicePipe.ServiceName) == ErrorServiceDoesNotExist)
        {
            Console.WriteLine($"{ServicePipe.ServiceName} is not installed.");
        }
        else
        {
            // Deleting a service that still runs only marks it for deletion:
            // it would go on serving, from files this is about to remove.
            if (!StopAndWait())
            {
                Console.WriteLine(
                    $"It was not removed. Stop the service (sc stop {ServicePipe.ServiceName}) and run this again.");
                return ErrorServiceRequestTimeout;
            }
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

    /// <summary>Stop the service and wait until it has. False (and says why) when it can't be seen to have stopped.</summary>
    private static bool StopAndWait()
    {
        try
        {
            using var service = new ServiceController(ServicePipe.ServiceName);
            if (service.Status == ServiceControllerStatus.Stopped)
            {
                return true;
            }
            if (service.Status != ServiceControllerStatus.StopPending)
            {
                service.Stop();
            }
            service.WaitForStatus(ServiceControllerStatus.Stopped, StateTimeout);
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Could not stop the service: {ex.Message}");
            return false;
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

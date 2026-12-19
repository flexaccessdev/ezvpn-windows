using System.Runtime.InteropServices;
using Ezvpn.App.Services;
using Ezvpn.App.ViewModels;
using Ezvpn.Core;
using Ezvpn.Core.Interop;
using Microsoft.UI.Xaml;

namespace Ezvpn.App;

/// <summary>Application entry point.</summary>
public partial class App : Application
{
    private const uint MbIconError = 0x10;

    /// <summary>
    /// The argument the sign-in start (the MSI's Run entry) passes: open to the
    /// tray, not the window, and only when there is a profile to turn back on.
    /// </summary>
    public const string AtSignInArgument = "--at-sign-in";

    private MainWindow? _window;

    // Held for the process's life: one app per signed-in user (a mock run is
    // its own). A second launch shows this one's window and exits.
    private Mutex? _instance;
    private EventWaitHandle? _showRequest;

    public App()
    {
        InitializeComponent();

        // Anything unhandled that reaches the framework (e.g. a throwing async
        // event handler) would otherwise crash the app as a "stowed exception"
        // with no message. Log it and show it, but keep running — the window is
        // already up, so a single failed action shouldn't kill the process.
        UnhandledException += (_, e) =>
        {
            e.Handled = true;
            TryLog("Unhandled exception", e.Exception.ToString());
            MessageBox(IntPtr.Zero, e.Exception.Message, "ezvpn error", MbIconError);
        };
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            // Fail fast if the native DLLs aren't beside the app: without ezvpn.dll
            // the process would crash on the first P/Invoke with no window (the
            // app generates and reads auth keys through it); without wintun.dll
            // the tunnel service, which runs from this same directory, could not
            // create the adapter and Connect would fail later.
            EzvpnSession.EnsureNativeDependencies();

            // EZVPN_KEYCHAIN=mock: secrets in memory, profiles in their own
            // directory, before anything reads either. Any other value is
            // refused here rather than read as Credential Manager.
            bool mock;
            try
            {
                mock = KeychainMode.IsMock(Environment.GetEnvironmentVariable(KeychainMode.Variable));
            }
            catch (ArgumentException ex)
            {
                ReportFatalStartup("ezvpn cannot start", ex.Message);
                return;
            }
            var atSignIn = Environment.GetCommandLineArgs().Skip(1).Contains(AtSignInArgument);
            var name = mock ? "ezvpn-app-mock" : "ezvpn-app";
            _instance = new Mutex(initiallyOwned: true, $@"Local\{name}", out var first);
            _showRequest = new EventWaitHandle(false, EventResetMode.AutoReset, $@"Local\{name}-show");
            if (!first)
            {
                // Already running (in the tray, say, since sign-in): show that
                // one, unless this is the sign-in start itself.
                if (!atSignIn)
                {
                    _showRequest.Set();
                }
                Exit();
                return;
            }
            if (atSignIn && (mock || !TunnelsManager.HasProfileToResume()))
            {
                // Nothing was on when this user's last session ended.
                Exit();
                return;
            }
            if (mock)
            {
                SecretStore.UseMemory();
            }

            _window = new MainWindow();
            var window = _window;
            ThreadPool.RegisterWaitForSingleObject(
                _showRequest,
                (_, _) => window.DispatcherQueue.TryEnqueue(window.ShowMainWindow),
                null,
                Timeout.Infinite,
                executeOnlyOnce: false);
            if (!atSignIn)
            {
                _window.Activate();
            }
        }
        catch (EzvpnException ex)
        {
            // Expected, actionable message (missing native deps) — no stack trace.
            ReportFatalStartup("ezvpn cannot start", ex.Message);
        }
        catch (Exception ex)
        {
            // Any other startup failure (e.g. a missing resources.pri would surface
            // here rather than as a silent stowed-exception crash).
            ReportFatalStartup("ezvpn failed to start", ex.ToString());
        }
    }

    /// <summary>Log a fatal startup error, show it, and exit — the app can't run.</summary>
    private void ReportFatalStartup(string caption, string detail)
    {
        TryLog(caption, detail);
        MessageBox(IntPtr.Zero, detail, caption, MbIconError);
        Exit();
    }

    /// <summary>
    /// Best-effort append to <c>%LOCALAPPDATA%\ezvpn\startup-error.log</c>. (The
    /// tunnel's own log is the service's, <c>%ProgramData%\ezvpn-service\ezvpn.log</c>.)
    /// </summary>
    private static void TryLog(string caption, string detail)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.DataDirectory);
            File.AppendAllText(
                Path.Combine(AppPaths.DataDirectory, "startup-error.log"),
                $"[{DateTimeOffset.Now:o}] {caption}{Environment.NewLine}{detail}{Environment.NewLine}{Environment.NewLine}");
        }
        catch
        {
            // Logging must never mask the original failure.
        }
    }

    [LibraryImport("user32.dll", EntryPoint = "MessageBoxW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int MessageBox(IntPtr hWnd, string text, string caption, uint type);
}

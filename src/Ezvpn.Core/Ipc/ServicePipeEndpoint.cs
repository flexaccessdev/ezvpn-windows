using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Ezvpn.Core.Ipc;

/// <summary>
/// The two ends of the service's named pipe, with the access control that
/// makes it safe for an unelevated app to hand a LocalSystem service its keys.
/// </summary>
[SupportedOSPlatform("windows")]
public static class ServicePipeEndpoint
{
    private const int BufferBytes = 64 * 1024;

    /// <summary>
    /// Who may do what on the pipe. SYSTEM (the service) and Administrators
    /// have full control. Interactive users — anyone logged on at the console
    /// or over Remote Desktop, elevated or not — may connect, read and write:
    /// the app runs unelevated, and like Windows' own VPN settings, connecting
    /// is not an administrator's task. A network logon has neither SID, so the
    /// pipe is not reachable over SMB by a standard user.
    ///
    /// The interactive rule is spelled out rather than "generic write" on
    /// purpose: generic write on a pipe includes creating a new *server*
    /// instance of it, which would let any user answer other users'
    /// connections.
    /// </summary>
    public static PipeSecurity CreateSecurity()
    {
        var security = new PipeSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.InteractiveSid, null),
            PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize, AccessControlType.Allow));
        return security;
    }

    /// <summary>
    /// Create one listening instance of the pipe <paramref name="name"/>
    /// (<see cref="ServicePipe.Name"/> in the service). Call again for each
    /// further connection to accept.
    /// </summary>
    public static NamedPipeServerStream Listen(string name) =>
        NamedPipeServerStreamAcl.Create(
            name,
            PipeDirection.InOut,
            NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous,
            BufferBytes,
            BufferBytes,
            CreateSecurity());

    /// <summary>
    /// Connect to the service's pipe. Throws
    /// <see cref="ServiceUnavailableException"/> when nothing serves it within
    /// <paramref name="timeout"/> (the service isn't installed or running) or
    /// this account isn't let in.
    /// </summary>
    public static async Task<Stream> ConnectAsync(string name, TimeSpan timeout)
    {
        // Exactly the rights the interactive rule grants (a generic-write open
        // would ask for create-instance too, and be refused), and at
        // identification level: the service may see who is calling but can
        // never act as them.
        var pipe = new NamedPipeClientStream(
            ".",
            name,
            PipeAccessRights.ReadWrite,
            PipeOptions.Asynchronous,
            TokenImpersonationLevel.Identification,
            HandleInheritability.None);
        try
        {
            await pipe.ConnectAsync((int)timeout.TotalMilliseconds).ConfigureAwait(false);
            return pipe;
        }
        catch (Exception ex) when (ex is TimeoutException or IOException)
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            throw new ServiceUnavailableException("The ezvpn service isn't running.", ex);
        }
        catch (UnauthorizedAccessException ex)
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            throw new ServiceUnavailableException(
                "This account isn't allowed to use the ezvpn service. Sign in to Windows at the PC or over Remote Desktop.",
                ex);
        }
        catch
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}

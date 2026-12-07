using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace Ezvpn.Service;

/// <summary>
/// <c>%ProgramData%\ezvpn-service</c>: the service's log, and the core's lock
/// files (<see cref="RuntimeDirectoryVariable"/> points the core here).
///
/// It is the service's alone, and deliberately not <c>%ProgramData%\ezvpn</c>:
/// that is where the <c>ezvpn</c> command-line client keeps its configuration
/// and keys by default, with whatever access its administrator gave them, and
/// the service has no business there.
///
/// <c>%ProgramData%</c> lets every user create a subdirectory, and a
/// LocalSystem service that writes and renames files where a user can plant
/// one is a way to make it overwrite something else. So the service uses the
/// directory only with SYSTEM and Administrators in full control, users
/// reading (the log is meant to be read), and Administrators as owner — a
/// user who made the directory would otherwise keep the right to change its
/// access back. It creates the directory that way, and one that is there
/// already and is anything else it takes over, as other VPN services do with
/// theirs: a user who made it first must not be able to keep the service
/// from starting. What that user left inside is not touched (neither its
/// owner nor its access, which for a hard link would be another file's): the
/// service only ever opens its own file names there.
/// </summary>
internal static partial class ServiceDataDirectory
{
    /// <summary>The core's override for where it keeps its lock files.</summary>
    public const string RuntimeDirectoryVariable = "EZVPN_RUNTIME_DIR";

    private const FileSystemRights UserRights = FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize;

    // Owner Administrators; a list of its own, taking nothing from
    // %ProgramData% (P); SYSTEM and Administrators full control, users
    // UserRights (0x1200a9), each handed down to what is made inside.
    private const string Sddl = "O:BAG:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;0x1200a9;;;BU)";

    public static string FullPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "ezvpn-service");

    /// <summary>
    /// Create the directory with the access above, or give it to one that is
    /// there without it. Returns whether an existing directory had to be taken
    /// over. Throws when the directory is a link, or can't be taken over (its
    /// maker denied the system the right to): the service then doesn't start
    /// rather than write somewhere another user controls.
    /// </summary>
    public static bool Secure()
    {
        var directory = new DirectoryInfo(FullPath);
        if (!directory.Exists)
        {
            var security = new DirectorySecurity();
            security.SetSecurityDescriptorSddlForm(Sddl);
            // Does nothing if someone made the directory in the meantime: the
            // checks below are what decide.
            directory.Create(security);
            directory.Refresh();
        }

        var tookOver = false;
        if (!directory.Attributes.HasFlag(FileAttributes.ReparsePoint) && Difference(directory) is not null)
        {
            TakeOver();
            tookOver = true;
            directory.Refresh();
        }

        // Checked however it came to be: only administrators and the system
        // can have made it this way, or can change it from here.
        if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            throw Refused("it is a link");
        }
        if (Difference(directory) is { } difference)
        {
            throw Refused(difference);
        }
        return tookOver;
    }

    /// <summary>How the directory's owner or access differs from what the service gives it; null when it doesn't.</summary>
    private static string? Difference(DirectoryInfo directory)
    {
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);

        DirectorySecurity actual;
        try
        {
            actual = directory.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
        }
        catch (UnauthorizedAccessException)
        {
            return "the system is denied access to it";
        }
        if (actual.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner
            || (owner != administrators && owner != system))
        {
            return "it belongs to someone else";
        }
        if (!actual.AreAccessRulesProtected)
        {
            return "it takes its access from the folder above";
        }
        foreach (FileSystemAccessRule rule in actual.GetAccessRules(
            includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)))
        {
            var who = (SecurityIdentifier)rule.IdentityReference;
            var allowed = rule.AccessControlType == AccessControlType.Deny
                || who == system
                || who == administrators
                || (who == users && (rule.FileSystemRights & ~UserRights) == 0);
            if (!allowed)
            {
                return "others can change it";
            }
        }
        return null;
    }

    // On a handle that does not follow a link, never by name: between the
    // look at the directory and this, whoever made it could put a link to
    // another directory in its place, and the owner and access would land
    // there. And on the directory alone: nothing is handed down to what is
    // already inside.
    private static void TakeOver()
    {
        const uint ReadControl = 0x00020000, WriteDac = 0x00040000, WriteOwner = 0x00080000;
        const uint OpenExisting = 3;
        const uint BackupSemantics = 0x02000000, OpenReparsePoint = 0x00200000;
        const uint OwnerInformation = 0x1, DaclInformation = 0x4;

        using var handle = CreateFileW(
            FullPath, ReadControl | WriteDac | WriteOwner, FileShare.ReadWrite | FileShare.Delete,
            0, OpenExisting, BackupSemantics | OpenReparsePoint, 0);
        if (handle.IsInvalid)
        {
            throw Refused("it can't be taken over: " + new Win32Exception(Marshal.GetLastPInvokeError()).Message);
        }
        var attributes = File.GetAttributes(handle);
        if (attributes.HasFlag(FileAttributes.ReparsePoint) || !attributes.HasFlag(FileAttributes.Directory))
        {
            throw Refused("it is a link");
        }
        var descriptor = new RawSecurityDescriptor(Sddl);
        var binary = new byte[descriptor.BinaryLength];
        descriptor.GetBinaryForm(binary, 0);
        if (!SetKernelObjectSecurity(handle, OwnerInformation | DaclInformation, binary))
        {
            throw Refused("it can't be taken over: " + new Win32Exception(Marshal.GetLastPInvokeError()).Message);
        }
    }

    private static IOException Refused(string why) => new(
        $"{FullPath} can't be used by the ezvpn service ({why}). Delete it from an administrator terminal and start the service again.");

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFileW(
        string name, uint access, FileShare share, nint security, uint disposition, uint flags, nint template);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetKernelObjectSecurity(SafeFileHandle handle, uint information, byte[] descriptor);
}

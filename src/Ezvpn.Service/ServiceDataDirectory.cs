using System.Security.AccessControl;
using System.Security.Principal;

namespace Ezvpn.Service;

/// <summary>
/// <c>%ProgramData%\ezvpn</c>, where the service logs (and the core keeps its
/// lock files).
///
/// <c>%ProgramData%</c> lets every user create files in a new subdirectory, and
/// a LocalSystem service that writes and renames files where any user can plant
/// one is a way to make it overwrite something else. So the service takes the
/// directory for itself before it writes there: SYSTEM and Administrators have
/// full control, users can only read (the log is meant to be read), and the
/// owner is Administrators — a user who created the directory first would
/// otherwise keep the right to change its permissions back. The same goes for
/// whatever is already inside it, which that user could have put there: each
/// file and directory is given the same owner and no access of its own.
/// </summary>
internal static class ServiceDataDirectory
{
    public static string FullPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "ezvpn");

    /// <summary>
    /// Create the directory, or take an existing one and its contents over,
    /// with the access above. Throws when it can't, or when the directory or
    /// anything in it is a link to somewhere else: the service then doesn't
    /// start rather than write through it.
    /// </summary>
    public static void Secure()
    {
        var directory = new DirectoryInfo(FullPath);
        if (directory.Exists)
        {
            RefuseLink(directory);
        }

        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.SetOwner(administrators);
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(
            administrators,
            FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
            FileSystemRights.ReadAndExecute, inherit, PropagationFlags.None, AccessControlType.Allow));

        if (directory.Exists)
        {
            directory.SetAccessControl(security);
            TakeOverContents(directory, administrators);
        }
        else
        {
            directory.Create(security);
        }
    }

    // Users can no longer add to the directory, so what is checked here stays
    // as it is found. Links are refused, never followed.
    private static void TakeOverContents(DirectoryInfo directory, SecurityIdentifier owner)
    {
        foreach (var entry in directory.EnumerateFileSystemInfos())
        {
            RefuseLink(entry);
            if (entry is DirectoryInfo child)
            {
                var security = new DirectorySecurity();
                security.SetOwner(owner);
                // No access rules of its own: only what the directory hands down.
                security.SetAccessRuleProtection(isProtected: false, preserveInheritance: false);
                child.SetAccessControl(security);
                TakeOverContents(child, owner);
            }
            else if (entry is FileInfo file)
            {
                var security = new FileSecurity();
                security.SetOwner(owner);
                security.SetAccessRuleProtection(isProtected: false, preserveInheritance: false);
                file.SetAccessControl(security);
            }
        }
    }

    private static void RefuseLink(FileSystemInfo entry)
    {
        if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            throw new IOException($"{entry.FullName} is a link; refusing to use {FullPath}.");
        }
    }
}

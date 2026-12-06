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
/// otherwise keep the right to change its permissions back.
/// </summary>
internal static class ServiceDataDirectory
{
    public static string FullPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "ezvpn");

    /// <summary>
    /// Create the directory, or take an existing one over, with the access
    /// above. Throws when it can't, or when the path is a link to somewhere
    /// else: the caller then logs nothing rather than write through it.
    /// </summary>
    public static void Secure()
    {
        var directory = new DirectoryInfo(FullPath);
        if (directory.Exists && directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            throw new IOException($"{FullPath} is a link; refusing to use it.");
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
        }
        else
        {
            directory.Create(security);
        }
    }
}

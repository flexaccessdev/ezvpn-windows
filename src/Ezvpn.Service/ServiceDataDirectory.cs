using System.Security.AccessControl;
using System.Security.Principal;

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
/// one is a way to make it overwrite something else. So the directory is only
/// ever used as the service itself made it: created with SYSTEM and
/// Administrators in full control, users reading (the log is meant to be
/// read), and Administrators as owner. One that is there already and is
/// anything else was made by someone else, who may have filled it too: it is
/// refused, not repaired, and nothing in it is touched.
/// </summary>
internal static class ServiceDataDirectory
{
    /// <summary>The core's override for where it keeps its lock files.</summary>
    public const string RuntimeDirectoryVariable = "EZVPN_RUNTIME_DIR";

    private const FileSystemRights UserRights = FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize;

    public static string FullPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "ezvpn-service");

    /// <summary>
    /// Create the directory with the access above, or check that the one
    /// there has it. Throws when it does not: the service then doesn't start
    /// rather than write somewhere another user prepared.
    /// </summary>
    public static void Secure()
    {
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);

        var directory = new DirectoryInfo(FullPath);
        if (!directory.Exists)
        {
            const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.SetOwner(administrators);
            security.AddAccessRule(new FileSystemAccessRule(
                system, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(
                administrators, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(
                users, UserRights, inherit, PropagationFlags.None, AccessControlType.Allow));
            // Does nothing if someone made the directory in the meantime: the
            // check below is what decides.
            directory.Create(security);
            directory.Refresh();
        }

        // Checked whether it was just made or not: only administrators and
        // the system can have made it this way, or can change it from here.
        if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            throw Refused("it is a link");
        }
        var actual = directory.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
        if (actual.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner
            || (owner != administrators && owner != system))
        {
            throw Refused("it belongs to someone else");
        }
        if (!actual.AreAccessRulesProtected)
        {
            throw Refused("it takes its access from the folder above");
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
                throw Refused("others can change it");
            }
        }
    }

    private static IOException Refused(string why) => new(
        $"{FullPath} is not the ezvpn service's own ({why}). Delete it from an administrator terminal and start the service again.");
}

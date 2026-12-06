namespace Ezvpn.App.Services;

/// <summary>Where the app keeps its own files.</summary>
public static class AppPaths
{
    /// <summary>
    /// <c>%LOCALAPPDATA%\ezvpn</c>: the user's profiles and the app's startup
    /// error log. Local rather than roaming, like the Credential Manager
    /// entries (persisted per machine) the profiles refer to.
    /// </summary>
    public static string DataDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ezvpn");
}

using System.Text.Json;
using Ezvpn.Core;

namespace Ezvpn.App.Services;

/// <summary>
/// Persists <see cref="TunnelProfile"/> records as JSON files under
/// <c>%LOCALAPPDATA%\ezvpn\profiles\</c>: the app runs unelevated, and its
/// profiles belong to the user, like the secrets they go with. One file per
/// profile, named by id. No secret is stored here — the profile's auth key and
/// relay token live in Credential Manager, see <see cref="SecretStore"/>.
///
/// An <c>EZVPN_KEYCHAIN=mock</c> run (see <see cref="KeychainMode"/>) uses
/// <c>%LOCALAPPDATA%\ezvpn\mock-profiles\</c> instead, emptied here at start:
/// the previous mock run's secrets died with its process, so its profiles
/// could never connect, and the real profiles are never read or written.
/// </summary>
public sealed class ProfileStore
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    private readonly string _dir;

    public ProfileStore(bool mock)
    {
        _dir = Path.Combine(AppPaths.DataDirectory, mock ? "mock-profiles" : "profiles");
        if (mock && Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
        Directory.CreateDirectory(_dir);
    }

    private string PathFor(Guid id) => Path.Combine(_dir, id.ToString("N") + ".json");

    /// <summary>Whether a real (not mock) profile with this id is saved, without loading the store.</summary>
    public static bool Exists(Guid id) =>
        File.Exists(Path.Combine(AppPaths.DataDirectory, "profiles", id.ToString("N") + ".json"));

    public IReadOnlyList<TunnelProfile> LoadAll()
    {
        var result = new List<TunnelProfile>();
        foreach (var file in Directory.EnumerateFiles(_dir, "*.json"))
        {
            try
            {
                var profile = JsonSerializer.Deserialize<TunnelProfile>(File.ReadAllText(file));
                if (profile is not null && profile.Id != Guid.Empty)
                {
                    result.Add(profile);
                }
            }
            catch (Exception ex) when (ex is JsonException or IOException)
            {
                // Skip a corrupt/locked profile file rather than failing startup.
            }
        }
        return result.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public void Save(TunnelProfile profile)
    {
        var path = PathFor(profile.Id);
        var tmp = path + ".tmp";

        // Write to a sibling temp file first, then atomically swap it in, so a
        // crash or I/O failure mid-write can never leave a truncated profile.
        File.WriteAllText(tmp, JsonSerializer.Serialize(profile, Options));
        try
        {
            if (File.Exists(path))
            {
                File.Replace(tmp, path, null);
            }
            else
            {
                File.Move(tmp, path);
            }
        }
        catch
        {
            try
            {
                if (File.Exists(tmp))
                {
                    File.Delete(tmp);
                }
            }
            catch
            {
                // Best-effort cleanup; surface the original failure below.
            }
            throw;
        }
    }

    public void Delete(Guid id)
    {
        var path = PathFor(id);
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }
}

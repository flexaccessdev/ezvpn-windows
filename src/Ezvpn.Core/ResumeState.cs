namespace Ezvpn.Core;

/// <summary>
/// The profile to turn back on at the user's next sign-in: remembered when
/// one connects, forgotten when the user disconnects it or deletes it. A Quit,
/// a sign-out or a shutdown leaves it remembered, which is what brings the
/// VPN back at the next sign-in. One small file holding the profile id; a
/// missing or unreadable file is nothing remembered. Without a path (a mock
/// keychain run) it lives in memory only. The file is read once: from then on
/// this instance's own copy answers, so a write or delete that fails (and
/// throws) still counts for the rest of the run.
/// </summary>
public sealed class ResumeState
{
    private readonly string? _path;
    private Guid? _memory;
    private bool _loaded;

    public ResumeState(string? path) => _path = path;

    /// <summary>The remembered profile, or null.</summary>
    public Guid? Load()
    {
        if (_path is null || _loaded)
        {
            return _memory;
        }
        _loaded = true;
        try
        {
            _memory = Guid.TryParse(File.ReadAllText(_path).Trim(), out var id) && id != Guid.Empty ? id : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _memory = null;
        }
        return _memory;
    }

    public void Remember(Guid id)
    {
        _memory = id;
        _loaded = true;
        if (_path is null)
        {
            return;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var tmp = _path + ".tmp";
        File.WriteAllText(tmp, id.ToString("D"));
        File.Move(tmp, _path, overwrite: true);
    }

    /// <summary>Forget <paramref name="id"/> if it is the one remembered.</summary>
    public void Forget(Guid id)
    {
        if (Load() != id)
        {
            return;
        }
        _memory = null;
        if (_path is null)
        {
            return;
        }
        File.Delete(_path);
    }
}

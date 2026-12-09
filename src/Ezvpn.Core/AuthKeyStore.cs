namespace Ezvpn.Core;

/// <summary>One persisted auth key. Its public key ID is derived, never stored.</summary>
public sealed record StoredAuthKey(string Id, string Name, string Secret);

/// <summary>
/// Persistence for the app's named auth keys, one record per key. Implemented
/// over an <see cref="ISecretBackend"/> (see <see cref="CredentialAuthKeyStore"/>); the
/// interface exists so <see cref="AuthKeyStore"/> stays pure and testable.
///
/// Unlike the Apple and Android apps — which keep the whole list as a single
/// Keychain / encrypted-preferences document — records are stored individually
/// here, because a Credential Manager blob caps out at 2560 bytes (about nine
/// keys). Per-record writes also mean an add, rename or delete never rewrites
/// the other keys.
/// </summary>
public interface IAuthKeyRecordStore
{
    /// <summary>
    /// Every stored record, in any order. Throws when the store exists but
    /// cannot be read — "nothing stored yet" is an empty list, never a failure.
    /// </summary>
    IReadOnlyList<StoredAuthKey> LoadAll();

    /// <summary>Add or overwrite the record with this id.</summary>
    void Save(StoredAuthKey record);

    /// <summary>Remove the record with this id (no-op if absent).</summary>
    void Delete(string id);
}

/// <summary>
/// The app's shared, named client auth keys — the same model the Apple and
/// Android apps use: one list of keypairs that profiles reference by id
/// (<see cref="TunnelProfile.AuthKeyId"/>), so several profiles can
/// authenticate with one device identity instead of pasting the same secret
/// into each.
///
/// Public key IDs are never persisted — each is re-derived from its
/// secret on load. A stored secret the core refuses is not a key and is left
/// out. A check that failed is no refusal: its key is left out too, and the
/// list then counts as not read in full (<see cref="LoadError"/>), with every
/// write refused. The tunnel never reads this list: saving a profile copies the selected
/// key's secret into that profile's own credential, which is what
/// <c>ezvpn_start</c> is handed.
///
/// Mutating methods return a user-facing error message, or null on success, and
/// leave the in-memory list untouched when the write did not land — so what is
/// on screen is always what is actually stored.
/// </summary>
public sealed class AuthKeyStore
{
    /// <summary>
    /// One named keypair. <see cref="PublicKeyId"/> (<c>mldsa87-id:…</c>)
    /// is derived, not persisted.
    /// </summary>
    public sealed record Key(string Id, string Name, string Secret, string PublicKeyId);

    private readonly IAuthKeyRecordStore _storage;
    private readonly Func<string, SecretKeyCheck> _check;
    private readonly List<Key> _keys = new();

    /// <param name="storage">Where the records live.</param>
    /// <param name="check">
    /// What the core makes of a secret: its public key ID
    /// (<c>mldsa87-id:…</c>), a refusal, or a check that failed — normally
    /// <c>AuthKey.Check</c>. It is also the validator for a pasted secret, so
    /// the key format stays owned by the Rust core.
    /// </param>
    public AuthKeyStore(IAuthKeyRecordStore storage, Func<string, SecretKeyCheck> check)
    {
        _storage = storage;
        _check = check;

        IReadOnlyList<StoredAuthKey> stored;
        try
        {
            stored = storage.LoadAll();
        }
        catch (Exception ex)
        {
            LoadError = $"Couldn't read the key list: {ex.Message} " +
                "Keys can't be changed until it can be read.";
            return;
        }

        foreach (var record in stored)
        {
            // A record whose secret the core refuses is not a key — leave it
            // out of the view rather than carry one that can never connect. A
            // check that failed says nothing about its record, which may be a
            // key: it is left out too, the keys that did check stay usable,
            // and the list counts as not read in full.
            switch (_check(record.Secret))
            {
                case SecretKeyCheck.Valid valid:
                    _keys.Add(new Key(record.Id, record.Name, record.Secret, valid.PublicKeyId));
                    break;
                case SecretKeyCheck.Failed failed:
                    LoadError = "Couldn't read the whole key list: a stored key could not be " +
                        $"checked ({failed.Reason}). Keys can't be changed until it can be read.";
                    break;
            }
        }

        _keys.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Why the stored keys couldn't be read in full, or null once they were
    /// (nothing stored counts as read: a fresh install genuinely has no keys).
    /// The store not handing them over, or a stored key's check failing. While this
    /// is set the list on screen is not what is stored, so every write is
    /// refused — adding a key whose name or secret duplicates an unseen one, or
    /// deleting from a list that isn't really empty, would only make it worse.
    /// </summary>
    public string? LoadError { get; }

    /// <summary>The keys, ordered by name.</summary>
    public IReadOnlyList<Key> Keys => _keys;

    /// <summary>The key with this id, or null if it isn't (or is no longer) listed.</summary>
    public Key? Find(string? id) =>
        string.IsNullOrEmpty(id) ? null : _keys.FirstOrDefault(k => k.Id == id);

    /// <summary>
    /// Validate and add a key: the name follows the profile-name rules (trimmed,
    /// required, unique ignoring case) and the secret must parse. The same
    /// keypair twice under two names is an accidental re-add, not a use case.
    /// </summary>
    public string? Add(string? name, string? secret, out Key? added)
    {
        added = null;
        if (LoadError is not null)
        {
            return LoadError;
        }

        var trimmedName = (name ?? "").Trim();
        var nameError = TunnelValidation.ValidateName(
            trimmedName, _keys.Select(k => k.Name), subject: "key");
        if (nameError is not null)
        {
            return nameError;
        }

        var trimmedSecret = (secret ?? "").Trim();
        string publicKeyId;
        switch (_check(trimmedSecret))
        {
            case SecretKeyCheck.Valid valid:
                publicKeyId = valid.PublicKeyId;
                break;
            case SecretKeyCheck.Refused refused:
                return refused.Message;
            case SecretKeyCheck.Failed failed:
                // Not called invalid: the check said nothing about the secret.
                return $"The key could not be checked: {failed.Reason}.";
            default:
                throw new InvalidOperationException("Unknown secret key check.");
        }

        var duplicate = _keys.FirstOrDefault(k => k.PublicKeyId == publicKeyId);
        if (duplicate is not null)
        {
            return $"Key \"{duplicate.Name}\" already holds this secret.";
        }

        var key = new Key(Guid.NewGuid().ToString("N"), trimmedName, trimmedSecret, publicKeyId);
        var error = Write(new StoredAuthKey(key.Id, key.Name, key.Secret), "save");
        if (error is not null)
        {
            return error;
        }

        Insert(key);
        added = key;
        return null;
    }

    /// <summary>Rename a key; returns a user-facing error message, or null.</summary>
    public string? Rename(string id, string? newName)
    {
        if (LoadError is not null)
        {
            return LoadError;
        }

        var index = _keys.FindIndex(k => k.Id == id);
        if (index < 0)
        {
            return "That key is no longer in the list.";
        }

        var trimmed = (newName ?? "").Trim();
        var nameError = TunnelValidation.ValidateName(
            trimmed, _keys.Where(k => k.Id != id).Select(k => k.Name), subject: "key");
        if (nameError is not null)
        {
            return nameError;
        }

        var previous = _keys[index];
        if (previous.Name == trimmed)
        {
            return null;
        }

        var renamed = previous with { Name = trimmed };
        var error = Write(new StoredAuthKey(renamed.Id, renamed.Name, renamed.Secret), "rename");
        if (error is not null)
        {
            return error;
        }

        _keys.RemoveAt(index);
        Insert(renamed);
        return null;
    }

    /// <summary>
    /// Delete a key; returns a user-facing error message when the removal
    /// couldn't be written back (the key stays listed then, since it is still
    /// stored). Profiles already saved with this key keep working: their own copy
    /// of the secret is what connects. Deleting here only removes the key from
    /// the list the profile editor picks from.
    /// </summary>
    public string? Delete(string id)
    {
        if (LoadError is not null)
        {
            return LoadError;
        }

        var index = _keys.FindIndex(k => k.Id == id);
        if (index < 0)
        {
            return null;
        }

        try
        {
            _storage.Delete(id);
        }
        catch (Exception ex)
        {
            return $"Couldn't delete the key: {ex.Message}";
        }

        _keys.RemoveAt(index);
        return null;
    }

    /// <summary>
    /// Write one record, turning any storage failure into a user-facing message.
    /// The caller updates the in-memory list only once this returns null, so a
    /// failed write leaves the list exactly as it was.
    /// </summary>
    private string? Write(StoredAuthKey record, string verb)
    {
        try
        {
            _storage.Save(record);
            return null;
        }
        catch (Exception ex)
        {
            return $"Couldn't {verb} the key: {ex.Message}";
        }
    }

    /// <summary>Insert keeping <see cref="Keys"/> ordered by name.</summary>
    private void Insert(Key key)
    {
        var at = _keys.FindIndex(
            k => string.Compare(k.Name, key.Name, StringComparison.OrdinalIgnoreCase) > 0);
        _keys.Insert(at < 0 ? _keys.Count : at, key);
    }
}

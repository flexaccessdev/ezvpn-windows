using Ezvpn.Core;
using Xunit;

namespace Ezvpn.Core.Tests;

public class AuthKeyStoreTests
{
    /// <summary>
    /// The mock keychain (<see cref="MemorySecretBackend"/>, what
    /// <c>EZVPN_KEYCHAIN=mock</c> runs on) with fault injection:
    /// <see cref="FailOn"/> makes one kind of call blow up, the way a Credential
    /// Manager failure would.
    /// </summary>
    private sealed class FlakySecrets : ISecretBackend
    {
        private readonly MemorySecretBackend _inner = new();
        public string? FailOn { get; set; } // "enumerate", "write" or "delete"

        public void Write(string target, string value)
        {
            if (FailOn == "write")
            {
                throw new InvalidOperationException("CredWrite failed (error 87).");
            }
            _inner.Write(target, value);
        }

        public string? Read(string target) => _inner.Read(target);

        public void Delete(string target)
        {
            if (FailOn == "delete")
            {
                throw new InvalidOperationException("CredDelete failed (error 5).");
            }
            _inner.Delete(target);
        }

        public IReadOnlyList<(string Suffix, string Value)> Enumerate(string prefix) =>
            FailOn == "enumerate"
                ? throw new InvalidOperationException("CredEnumerate failed (error 5).")
                : _inner.Enumerate(prefix);
    }

    /// <summary>What is actually stored, read back through the real record format.</summary>
    private static Dictionary<string, StoredAuthKey> Stored(FlakySecrets secrets) =>
        new CredentialAuthKeyStore(secrets).LoadAll().ToDictionary(r => r.Id);

    // Public key IDs are derived, never stored: the fake mirrors the Rust
    // core by accepting only the "mldsa87-sec:" form and deriving a matching
    // ID, by calling a key whose checksum does not match mistyped (here: one
    // that ends in '!'), and by failing the check for one that ends in '?',
    // the way the key library failing on a well-formed key would.
    private static SecretKeyCheck Derive(string secret)
    {
        if (!secret.StartsWith("mldsa87-sec:", StringComparison.Ordinal))
        {
            return new SecretKeyCheck.Refused(SecretKeyRefusal.Malformed);
        }

        if (secret.EndsWith('!'))
        {
            return new SecretKeyCheck.Refused(SecretKeyRefusal.Mistyped);
        }

        if (secret.EndsWith('?'))
        {
            return new SecretKeyCheck.Failed("the key library failed");
        }

        return new SecretKeyCheck.Valid("mldsa87-id:" + secret["mldsa87-sec:".Length..]);
    }

    private static AuthKeyStore StoreOver(FlakySecrets secrets) =>
        new(new CredentialAuthKeyStore(secrets), Derive);

    [Fact]
    public void Add_StoresTheRecordAndDerivesThePublicKeyId()
    {
        var storage = new FlakySecrets();
        var store = StoreOver(storage);

        Assert.Null(store.Add("laptop", "  mldsa87-sec:AAAA  ", out var added));
        Assert.NotNull(added);
        Assert.Equal("laptop", added!.Name);
        // The secret is trimmed and the public key ID derived, not persisted.
        Assert.Equal("mldsa87-sec:AAAA", added.Secret);
        Assert.Equal("mldsa87-id:AAAA", added.PublicKeyId);
        Assert.Equal(added.Secret, Assert.Single(Stored(storage)).Value.Secret);
        Assert.Same(added, store.Find(added.Id));
    }

    [Fact]
    public void Add_RejectsBlankAndDuplicateNames()
    {
        var store = StoreOver(new FlakySecrets());
        store.Add("laptop", "mldsa87-sec:AAAA", out _);

        Assert.NotNull(store.Add("", "mldsa87-sec:BBBB", out _));
        Assert.Contains("A key with this name", store.Add("Laptop", "mldsa87-sec:BBBB", out _));
        Assert.Single(store.Keys);
    }

    [Fact]
    public void Add_RejectsAnUnparsableSecret()
    {
        var store = StoreOver(new FlakySecrets());

        Assert.Contains("Not a valid secret key", store.Add("laptop", "hunter2", out var added));
        Assert.Null(added);
        Assert.Empty(store.Keys);
    }

    [Fact]
    public void Add_SaysWhetherARefusedSecretWasMistyped()
    {
        var store = StoreOver(new FlakySecrets());

        Assert.Equal(
            "The secret key's checksum does not match: check it for a mistyped character.",
            store.Add("laptop", "mldsa87-sec:AAA!", out var added));
        Assert.Null(added);
        Assert.Equal(
            "Not a valid secret key (expected mldsa87-sec: and 48 more characters).",
            store.Add("laptop", "hunter2", out _));
        Assert.Empty(store.Keys);
    }

    [Fact]
    public void Add_DoesNotCallAKeyInvalidWhenItsCheckFailed()
    {
        var storage = new FlakySecrets();
        var store = StoreOver(storage);

        Assert.Equal(
            "The key could not be checked: the key library failed.",
            store.Add("laptop", "mldsa87-sec:AAA?", out var added));
        Assert.Null(added);
        Assert.Empty(store.Keys);
        Assert.Empty(Stored(storage));
    }

    [Fact]
    public void Add_RejectsTheSameKeypairTwice()
    {
        var store = StoreOver(new FlakySecrets());
        store.Add("laptop", "mldsa87-sec:AAAA", out _);

        Assert.Contains("already holds this secret", store.Add("desktop", "mldsa87-sec:AAAA", out _));
        Assert.Single(store.Keys);
    }

    [Fact]
    public void Add_LeavesTheListUntouchedWhenTheWriteFails()
    {
        var storage = new FlakySecrets { FailOn = "write" };
        var store = StoreOver(storage);

        Assert.Contains("CredWrite failed", store.Add("laptop", "mldsa87-sec:AAAA", out var added));
        Assert.Null(added);
        Assert.Empty(store.Keys);
        Assert.Empty(Stored(storage));
    }

    [Fact]
    public void Rename_ValidatesAndPersists()
    {
        var storage = new FlakySecrets();
        var store = StoreOver(storage);
        store.Add("laptop", "mldsa87-sec:AAAA", out var key);
        store.Add("desktop", "mldsa87-sec:BBBB", out _);

        Assert.NotNull(store.Rename(key!.Id, "  Desktop "));       // duplicate
        Assert.NotNull(store.Rename(key.Id, "   "));               // blank
        Assert.Null(store.Rename(key.Id, "  work laptop "));

        Assert.Equal("work laptop", store.Find(key.Id)!.Name);
        Assert.Equal("work laptop", Stored(storage)[key.Id].Name);
        // The secret rides along unchanged.
        Assert.Equal("mldsa87-sec:AAAA", Stored(storage)[key.Id].Secret);
    }

    [Fact]
    public void Rename_KeepsTheStoredNameWhenTheWriteFails()
    {
        var storage = new FlakySecrets();
        var store = StoreOver(storage);
        store.Add("laptop", "mldsa87-sec:AAAA", out var key);

        storage.FailOn = "write";
        Assert.Contains("CredWrite failed", store.Rename(key!.Id, "renamed"));
        Assert.Equal("laptop", store.Find(key.Id)!.Name);
    }

    [Fact]
    public void Delete_RemovesTheRecord_AndKeepsItWhenTheWriteFails()
    {
        var storage = new FlakySecrets();
        var store = StoreOver(storage);
        store.Add("laptop", "mldsa87-sec:AAAA", out var key);

        storage.FailOn = "delete";
        Assert.Contains("CredDelete failed", store.Delete(key!.Id));
        Assert.Single(store.Keys);

        storage.FailOn = null;
        Assert.Null(store.Delete(key.Id));
        Assert.Empty(store.Keys);
        Assert.Empty(Stored(storage));
        // Deleting what is already gone is a no-op, not an error.
        Assert.Null(store.Delete(key.Id));
    }

    [Fact]
    public void Keys_AreOrderedByNameAndStayOrderedThroughEdits()
    {
        var store = StoreOver(new FlakySecrets());
        store.Add("zeta", "mldsa87-sec:AAAA", out _);
        store.Add("alpha", "mldsa87-sec:BBBB", out var alpha);
        store.Add("Mid", "mldsa87-sec:CCCC", out _);

        Assert.Equal(new[] { "alpha", "Mid", "zeta" }, store.Keys.Select(k => k.Name));

        store.Rename(alpha!.Id, "omega");
        Assert.Equal(new[] { "Mid", "omega", "zeta" }, store.Keys.Select(k => k.Name));
    }

    [Fact]
    public void Load_LeavesOutRecordsTheCoreRefuses_WithoutDeletingThem()
    {
        var storage = new FlakySecrets();
        var records = new CredentialAuthKeyStore(storage);
        records.Save(new StoredAuthKey("a", "good", "mldsa87-sec:AAAA"));
        records.Save(new StoredAuthKey("b", "corrupt", "garbage"));

        var store = StoreOver(storage);

        Assert.Equal("good", Assert.Single(store.Keys).Name);
        // A refused record is no key, and the rest of the list was read.
        Assert.Null(store.LoadError);
        Assert.Equal(2, Stored(storage).Count);
    }

    [Fact]
    public void Load_AFailedCheckIsNoRefusal_AndRefusesEveryWrite()
    {
        var storage = new FlakySecrets();
        var records = new CredentialAuthKeyStore(storage);
        records.Save(new StoredAuthKey("a", "good", "mldsa87-sec:AAAA"));
        records.Save(new StoredAuthKey("b", "unchecked", "mldsa87-sec:BBB?"));

        var store = StoreOver(storage);

        // The key whose check failed may be a key: it is left out, the one
        // that did check stays usable, and the list is not the whole stored one.
        Assert.Equal("good", Assert.Single(store.Keys).Name);
        Assert.Equal("mldsa87-sec:AAAA", store.Find("a")?.Secret);
        Assert.Contains("a stored key could not be checked (the key library failed)", store.LoadError);
        Assert.Equal(store.LoadError, store.Add("laptop", "mldsa87-sec:CCCC", out _));
        Assert.Equal(store.LoadError, store.Rename("a", "renamed"));
        Assert.Equal(store.LoadError, store.Delete("a"));
        Assert.Equal(new[] { "good", "unchecked" }, Stored(storage).Values.Select(r => r.Name).Order());
    }

    [Fact]
    public void AnUnreadableStore_ReportsAndRefusesEveryWrite()
    {
        var storage = new FlakySecrets { FailOn = "enumerate" };
        var store = StoreOver(storage);

        Assert.NotNull(store.LoadError);
        Assert.Empty(store.Keys);
        // An empty list here is a partial view of the real one, so adding,
        // renaming or deleting against it would only make things worse.
        Assert.Equal(store.LoadError, store.Add("laptop", "mldsa87-sec:AAAA", out _));
        Assert.Equal(store.LoadError, store.Rename("a", "laptop"));
        Assert.Equal(store.LoadError, store.Delete("a"));
        storage.FailOn = null;
        Assert.Empty(Stored(storage));
    }

    [Fact]
    public void AnEmptyStore_IsNotALoadFailure()
    {
        var store = StoreOver(new FlakySecrets());

        Assert.Null(store.LoadError);
        Assert.Empty(store.Keys);
        Assert.Null(store.Find(""));
        Assert.Null(store.Find(null));
    }
}

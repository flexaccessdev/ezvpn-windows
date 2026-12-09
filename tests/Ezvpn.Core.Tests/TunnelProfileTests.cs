using System.Text.Json;
using Ezvpn.Core;
using Xunit;

namespace Ezvpn.Core.Tests;

public class TunnelProfileTests
{
    private static TunnelProfile Sample() => new()
    {
        Name = "work",
        ServerNodeId = "abc123",
        ServerFingerprint = TestKeys.Fingerprint,
        AuthKeyId = "key-1",
        RelayUrls = { "https://relay.example/" },
        RelayQuicAddrDiscovery = false,
        Routes = { "10.0.0.0/8" },
        Routes6 = { "fd00::/8" },
        MaxReconnectAttempts = 5,
    };

    [Fact]
    public void RoundTripsThroughJson()
    {
        var profile = Sample();

        var restored = JsonSerializer.Deserialize<TunnelProfile>(JsonSerializer.Serialize(profile));

        Assert.NotNull(restored);
        Assert.Equal(profile.Id, restored!.Id);
        Assert.Equal("work", restored.Name);
        Assert.Equal("abc123", restored.ServerNodeId);
        Assert.Equal(TestKeys.Fingerprint, restored.ServerFingerprint);
        Assert.True(restored.HasValidServerFingerprint);
        Assert.Equal("key-1", restored.AuthKeyId);
        Assert.Equal(profile.RelayUrls, restored.RelayUrls);
        Assert.False(restored.RelayQuicAddrDiscovery);
        Assert.Equal(profile.Routes, restored.Routes);
        Assert.Equal(profile.Routes6, restored.Routes6);
        Assert.Equal(5u, restored.MaxReconnectAttempts);
        Assert.Equal(profile.Instance, restored.Instance);
    }

    [Fact]
    public void SerializedShapeCarriesTheKeyIdAndNoSecret()
    {
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(Sample()));

        Assert.Equal("key-1", doc.RootElement.GetProperty("authKeyId").GetString());
        Assert.Equal(TestKeys.Fingerprint, doc.RootElement.GetProperty("serverFingerprint").GetString());
        Assert.False(doc.RootElement.TryGetProperty("hasValidServerFingerprint", out _));
        // The key's secret lives in Credential Manager; only the id is on disk.
        Assert.DoesNotContain(
            "mldsa87", JsonSerializer.Serialize(Sample()), StringComparison.Ordinal);
    }

    [Fact]
    public void AProfileSurvivesDeletingTheKeyItNames_AndCanBeRepointed()
    {
        var storage = new FakeRecordStore();
        var keys = new AuthKeyStore(storage, FakeDerive);
        keys.Add("laptop", "mldsa87-sec:AAAA", out var laptop);
        keys.Add("desktop", "mldsa87-sec:BBBB", out var desktop);

        var profile = Sample();
        profile.AuthKeyId = laptop!.Id;
        Assert.Null(keys.Delete(laptop.Id));

        // Deleting a key removes only that key: the profile still loads, still
        // names the key it was saved with, and keeps every other setting.
        var restored = JsonSerializer.Deserialize<TunnelProfile>(JsonSerializer.Serialize(profile))!;
        Assert.Equal(laptop.Id, restored.AuthKeyId);
        Assert.Equal("abc123", restored.ServerNodeId);
        Assert.Single(keys.Keys);

        // The editor shows no selection for it, and picking another key repairs
        // the profile — the id is just a reference, nothing cascades.
        Assert.Null(keys.Find(restored.AuthKeyId));
        restored.AuthKeyId = desktop!.Id;
        Assert.Equal("desktop", keys.Find(restored.AuthKeyId)?.Name);
    }

    /// <summary>Stand-in for the FFI derivation, as in <c>AuthKeyStoreTests</c>.</summary>
    private static SecretKeyCheck FakeDerive(string secret) =>
        secret.StartsWith("mldsa87-sec:", StringComparison.Ordinal)
            ? new SecretKeyCheck.Valid("mldsa87-id:" + secret["mldsa87-sec:".Length..])
            : new SecretKeyCheck.Refused(SecretKeyRefusal.Malformed);

    private sealed class FakeRecordStore : IAuthKeyRecordStore
    {
        private readonly Dictionary<string, StoredAuthKey> _records = new();

        public IReadOnlyList<StoredAuthKey> LoadAll() => _records.Values.ToList();

        public void Save(StoredAuthKey record) => _records[record.Id] = record;

        public void Delete(string id) => _records.Remove(id);
    }

    [Fact]
    public void QuicAddrDiscoveryReadsAsOnWhenAbsent()
    {
        var json = """
            {"id":"6b1c9d0e-0000-0000-0000-000000000000","name":"work",
             "serverNodeId":"abc123","authKeyId":"key-1",
             "relayUrls":["https://relay.example/"],"routes":[],"routes6":[],
             "autoReconnect":true}
            """;

        var profile = JsonSerializer.Deserialize<TunnelProfile>(json);

        Assert.NotNull(profile);
        Assert.True(profile!.RelayQuicAddrDiscovery);
    }

    [Fact]
    public void CloneIsAnIndependentCopy()
    {
        var original = Sample();

        var copy = original.Clone();
        copy.Name = "edited";
        copy.ServerFingerprint = "";
        copy.RelayUrls.Add("https://other.example/");
        copy.Routes.Clear();
        copy.Routes6.Add("fd01::/16");

        Assert.Equal(original.Id, copy.Id);
        Assert.Equal("work", original.Name);
        Assert.Equal(TestKeys.Fingerprint, original.ServerFingerprint);
        Assert.Equal(new[] { "https://relay.example/" }, original.RelayUrls);
        Assert.Equal(new[] { "10.0.0.0/8" }, original.Routes);
        Assert.Equal(new[] { "fd00::/8" }, original.Routes6);
    }

    [Fact]
    public void AProfileWithoutAFingerprintLoadsButCannotConnect()
    {
        // Loaded rather than dropped, so the editor can repair it; the app keeps
        // it from connecting until then.
        var json = """
            {"id":"6b1c9d0e-0000-0000-0000-000000000000","name":"work",
             "serverNodeId":"abc123","authKeyId":"key-1",
             "relayUrls":[],"routes":[],"routes6":[],"autoReconnect":true}
            """;

        var profile = JsonSerializer.Deserialize<TunnelProfile>(json);

        Assert.NotNull(profile);
        Assert.Equal("", profile!.ServerFingerprint);
        Assert.False(profile.HasValidServerFingerprint);
    }

    [Fact]
    public void AProfileWithoutAKeyDoesNotDeserialize()
    {
        // AuthKeyId is required with no default, so JSON that omits it fails
        // rather than loading as a keyless profile that could never connect.
        var json = """
            {"id":"6b1c9d0e-0000-0000-0000-000000000000","name":"work",
             "serverNodeId":"abc123","relayUrls":[],"routes":[],"routes6":[],
             "autoReconnect":true}
            """;

        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<TunnelProfile>(json));
    }
}

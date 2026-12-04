using System.Text.Json;
using Ezvpn.Core;
using Xunit;

namespace Ezvpn.Core.Tests;

public class EzvpnConfigTests
{
    [Fact]
    public void Build_EmitsSnakeCaseKeys_AndOmitsNulls()
    {
        var profile = new TunnelProfile
        {
            Name = "work",
            ServerNodeId = "abc123",
            ServerFingerprint = TestKeys.Fingerprint,
            AuthKeyId = "key-1",
            Routes = { "10.0.0.0/8" },
            Routes6 = { "fd00::/8" },
            RelayUrls = { "https://relay.example/" },
            AutoReconnect = true,
        };

        var json = EzvpnConfig.Build(profile, "mldsa87-sec:key");
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.Equal("abc123", root.GetProperty("server_node_id").GetString());
        Assert.Equal(TestKeys.Fingerprint, root.GetProperty("server_fingerprint").GetString());
        Assert.Equal("10.0.0.0/8", root.GetProperty("routes")[0].GetString());
        Assert.Equal("fd00::/8", root.GetProperty("routes6")[0].GetString());
        Assert.True(root.GetProperty("auto_reconnect").GetBoolean());
        Assert.Equal(profile.Instance, root.GetProperty("instance").GetString());
        // Null max attempts is omitted, not emitted as null.
        Assert.False(root.TryGetProperty("max_reconnect_attempts", out _));
        // The auth key is the one required secret and is always emitted.
        Assert.Equal("mldsa87-sec:key", root.GetProperty("auth_key").GetString());
        // No relay token was supplied, so the key is omitted.
        Assert.False(root.TryGetProperty("relay_auth_token", out _));
    }

    [Fact]
    public void Build_EmitsRelayAuthToken_WithCustomRelays()
    {
        var profile = new TunnelProfile
        {
            ServerNodeId = "node",
            ServerFingerprint = TestKeys.Fingerprint,
            AuthKeyId = "key-1",
            RelayUrls = { "https://relay.example/" },
        };

        var json = EzvpnConfig.Build(profile, "mldsa87-sec:key", "relay-secret");
        using var doc = JsonDocument.Parse(json);

        Assert.Equal("relay-secret", doc.RootElement.GetProperty("relay_auth_token").GetString());
    }

    [Fact]
    public void Build_OmitsBlankRelayAuthToken()
    {
        var profile = new TunnelProfile
        {
            ServerNodeId = "node",
            ServerFingerprint = TestKeys.Fingerprint,
            AuthKeyId = "key-1",
            RelayUrls = { "https://relay.example/" },
        };

        var json = EzvpnConfig.Build(profile, "mldsa87-sec:key", "   ");
        using var doc = JsonDocument.Parse(json);

        Assert.False(doc.RootElement.TryGetProperty("relay_auth_token", out _));
    }

    [Fact]
    public void Build_RelayAuthTokenWithoutRelays_Throws()
    {
        var profile = new TunnelProfile { ServerNodeId = "node", ServerFingerprint = TestKeys.Fingerprint, AuthKeyId = "key-1" };
        Assert.Throws<ArgumentException>(() => EzvpnConfig.Build(profile, "mldsa87-sec:key", "relay-secret"));
    }

    [Fact]
    public void Build_SendsQuicAddrDiscovery_OnlyWithCustomRelays()
    {
        var defaults = new TunnelProfile { ServerNodeId = "node", ServerFingerprint = TestKeys.Fingerprint, AuthKeyId = "key-1" };
        using (var doc = JsonDocument.Parse(EzvpnConfig.Build(defaults, "mldsa87-sec:key")))
        {
            // The core rejects the setting with the default relays, even when on.
            Assert.False(doc.RootElement.TryGetProperty("relay_quic_addr_discovery", out _));
        }

        var custom = new TunnelProfile
        {
            ServerNodeId = "node",
            ServerFingerprint = TestKeys.Fingerprint,
            AuthKeyId = "key-1",
            RelayUrls = { "https://relay.one/" },
        };
        using (var doc = JsonDocument.Parse(EzvpnConfig.Build(custom, "mldsa87-sec:key")))
        {
            Assert.True(doc.RootElement.GetProperty("relay_quic_addr_discovery").GetBoolean());
        }

        custom.RelayQuicAddrDiscovery = false;
        using (var doc = JsonDocument.Parse(EzvpnConfig.Build(custom, "mldsa87-sec:key")))
        {
            Assert.False(doc.RootElement.GetProperty("relay_quic_addr_discovery").GetBoolean());
        }
    }

    [Fact]
    public void Build_QuicAddrDiscoveryOffWithoutRelays_Throws()
    {
        var profile = new TunnelProfile
        {
            ServerNodeId = "node",
            ServerFingerprint = TestKeys.Fingerprint,
            AuthKeyId = "key-1",
            RelayQuicAddrDiscovery = false,
        };
        Assert.Throws<ArgumentException>(() => EzvpnConfig.Build(profile, "mldsa87-sec:key"));
    }

    [Fact]
    public void Build_IncludesAuthKeyAndMaxAttempts_WhenSet()
    {
        var profile = new TunnelProfile
        {
            ServerNodeId = "node",
            ServerFingerprint = TestKeys.Fingerprint,
            AuthKeyId = "key-1",
            MaxReconnectAttempts = 5,
        };

        var json = EzvpnConfig.Build(profile, "mldsa87-sec:AAAA");
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.Equal("mldsa87-sec:AAAA", root.GetProperty("auth_key").GetString());
        Assert.Equal(5u, root.GetProperty("max_reconnect_attempts").GetUInt32());
    }

    [Fact]
    public void Build_BlankOrNullAuthKey_Throws()
    {
        var profile = new TunnelProfile { ServerNodeId = "node", ServerFingerprint = TestKeys.Fingerprint, AuthKeyId = "key-1" };
        Assert.Throws<ArgumentException>(() => EzvpnConfig.Build(profile, null));
        Assert.Throws<ArgumentException>(() => EzvpnConfig.Build(profile, ""));
        Assert.Throws<ArgumentException>(() => EzvpnConfig.Build(profile, "   "));
    }

    [Fact]
    public void Build_TrimsTheServerFingerprint()
    {
        var profile = new TunnelProfile
        {
            ServerNodeId = "node",
            ServerFingerprint = $"  {TestKeys.Fingerprint}\n",
            AuthKeyId = "key-1",
        };

        using var doc = JsonDocument.Parse(EzvpnConfig.Build(profile, "mldsa87-sec:key"));

        Assert.Equal(TestKeys.Fingerprint, doc.RootElement.GetProperty("server_fingerprint").GetString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("SHA384:short")]
    [InlineData("SHA256:_5PxdZN4c1bbILDQ2xYqCdlR7RkSmyHgsGwAsW-IQyc8HwliX01KUeAhxbp1EUT3")]
    public void Build_MissingOrInvalidServerFingerprint_Throws(string fingerprint)
    {
        // The core requires the fingerprint; a profile without a valid one never
        // reaches ezvpn_start.
        var profile = new TunnelProfile { ServerNodeId = "node", ServerFingerprint = fingerprint, AuthKeyId = "key-1" };
        var ex = Assert.Throws<ArgumentException>(() => EzvpnConfig.Build(profile, "mldsa87-sec:key"));
        Assert.StartsWith(EzvpnConfig.MissingFingerprintMessage, ex.Message);
    }

    [Fact]
    public void Instance_IsStableAndAsciiSafe()
    {
        var profile = new TunnelProfile { AuthKeyId = "key-1" };
        Assert.StartsWith("gui_", profile.Instance);
        Assert.All(profile.Instance, c => Assert.True(char.IsLetterOrDigit(c) || c == '_'));
        Assert.Equal(profile.Instance, profile.Instance); // stable
    }
}

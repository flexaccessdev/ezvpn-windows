using System.Net;
using System.Net.Sockets;

namespace Ezvpn.Core;

/// <summary>
/// Pure, testable validation of profile fields — the .NET counterpart of the
/// Apple app's <c>TunnelNameValidation</c> / <c>IPPrefix</c>. Deeper checks
/// (whether the node id is a real iroh endpoint id, whether a routed prefix
/// overlaps the local network) are enforced by the Rust engine and surfaced as
/// start/status errors; this is fast client-side feedback only.
/// </summary>
public static class TunnelValidation
{
    public const int MaxNameLength = 64;

    /// <summary>
    /// Validate a profile name. Returns null if valid, else an error message.
    /// <paramref name="subject"/> names what is being named, so the same rules
    /// can report on an auth key ("A key with this name already exists.").
    /// </summary>
    public static string? ValidateName(
        string? name, IEnumerable<string>? existingNames = null, string subject = "profile")
    {
        var trimmed = (name ?? "").Trim();
        if (trimmed.Length == 0)
        {
            return "Name is required.";
        }
        if (trimmed.Length > MaxNameLength)
        {
            return $"Name must be at most {MaxNameLength} characters.";
        }
        if (existingNames is not null &&
            existingNames.Any(n => string.Equals(n.Trim(), trimmed, StringComparison.OrdinalIgnoreCase)))
        {
            return $"A {subject} with this name already exists.";
        }
        return null;
    }

    /// <summary>
    /// Light client-side check of the iroh server node id. The Rust core does the
    /// authoritative parse; here we only reject empty/whitespace input so the
    /// form gives immediate feedback.
    /// </summary>
    public static string? ValidateServerNodeId(string? nodeId)
    {
        var trimmed = (nodeId ?? "").Trim();
        if (trimmed.Length == 0)
        {
            return "Server node id is required.";
        }
        if (trimmed.Any(char.IsWhiteSpace))
        {
            return "Server node id must not contain spaces.";
        }
        return null;
    }

    /// <summary>
    /// Validate the server key fingerprint the profile pins. Unlike the node id
    /// this check is exact (see <see cref="ServerKeyFingerprint.IsValid"/>), so a
    /// mistyped fingerprint is caught on save rather than as a failed connect.
    /// </summary>
    public static string? ValidateServerFingerprint(string? fingerprint)
    {
        if (string.IsNullOrWhiteSpace(fingerprint))
        {
            return "Server key fingerprint is required — the server logs it at startup.";
        }
        if (!ServerKeyFingerprint.IsValid(fingerprint))
        {
            return "That is not a server key fingerprint. Paste the one the server logs at startup: "
                + $"{ServerKeyFingerprint.Prefix} followed by {ServerKeyFingerprint.EncodedLength} characters.";
        }
        return null;
    }

    /// <summary>
    /// Validate a profile's auth-key selection. A profile authenticates with one
    /// of the app's named keys (see <see cref="AuthKeyStore"/>), so an id is
    /// required; the secret itself is validated by the key store, which derives
    /// its public key ID through the Rust core.
    /// </summary>
    public static string? ValidateAuthKeyId(string? authKeyId)
    {
        if (string.IsNullOrWhiteSpace(authKeyId))
        {
            return "An auth key is required — pick one, or add one under Manage keys.";
        }
        return null;
    }

    /// <summary>Validate a single CIDR string for the given family. Null = valid.</summary>
    public static string? ValidateCidr(string? cidr, bool ipv6)
    {
        var trimmed = (cidr ?? "").Trim();
        if (trimmed.Length == 0)
        {
            return "Empty route.";
        }
        if (!IPNetwork.TryParse(trimmed, out var net))
        {
            return $"'{trimmed}' is not a valid CIDR.";
        }
        var family = net.BaseAddress.AddressFamily;
        if (ipv6 && family != AddressFamily.InterNetworkV6)
        {
            return $"'{trimmed}' is not an IPv6 route.";
        }
        if (!ipv6 && family != AddressFamily.InterNetwork)
        {
            return $"'{trimmed}' is not an IPv4 route.";
        }
        return null;
    }

    /// <summary>Validate every route in a list; returns the first error, or null.</summary>
    public static string? ValidateRoutes(IEnumerable<string> routes, bool ipv6)
    {
        foreach (var r in routes)
        {
            var err = ValidateCidr(r, ipv6);
            if (err is not null)
            {
                return err;
            }
        }
        return null;
    }

    /// <summary>
    /// Validate the optional relay token against the profile's relay URLs. The
    /// token is custom-relay-only, and the core sends it only over TLS or to a
    /// relay on this machine: it refuses the session when any relay URL is
    /// neither <c>https://</c> or <c>wss://</c>, nor <c>http://</c> or
    /// <c>ws://</c> to a loopback address or <c>localhost</c>, so that is
    /// refused here, naming the URL, rather than at connect time. Relay URL
    /// <em>format</em> is otherwise left to the core.
    /// </summary>
    public static string? ValidateRelayToken(string? token, IReadOnlyList<string> relayUrls)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return null;
        }
        if (relayUrls.Count == 0)
        {
            return "A relay token requires at least one relay URL.";
        }
        var insecure = relayUrls.FirstOrDefault(url => !TakesRelayToken(url));
        return insecure is null
            ? null
            : "A relay token is only sent over https:// or wss:// relay URLs, or http:// or ws:// ones on "
                + $"this machine (a loopback address or localhost), and {insecure} is neither.";
    }

    /// <summary>
    /// Whether <paramref name="url"/> may carry the relay token — the core's
    /// rule: an https or wss relay URL, or an http or ws one on this machine
    /// (schemes compare case-insensitively, as the core lower-cases them when
    /// parsing). For https and wss only the scheme is read: the rest of the URL
    /// is the core's to parse, and <see cref="Uri"/> rejects spellings it
    /// accepts (a percent-encoded host).
    /// </summary>
    private static bool TakesRelayToken(string url)
    {
        var colon = url.IndexOf(':');
        if (colon < 0)
        {
            return false;
        }
        var scheme = url[..colon];
        if (scheme.Equals("https", StringComparison.OrdinalIgnoreCase)
            || scheme.Equals("wss", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return (scheme.Equals("http", StringComparison.OrdinalIgnoreCase)
                || scheme.Equals("ws", StringComparison.OrdinalIgnoreCase))
            && IsOnThisMachine(url);
    }

    /// <summary>
    /// Whether <paramref name="url"/>'s host is on this machine: a loopback IP
    /// address (127.0.0.0/8, ::1) or <c>localhost</c>, where the token never
    /// leaves the host. A URL <see cref="Uri"/> cannot read is refused.
    /// </summary>
    private static bool IsOnThisMachine(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return false;
        }
        return uri.HostNameType switch
        {
            UriHostNameType.IPv4 or UriHostNameType.IPv6 =>
                IPAddress.TryParse(uri.DnsSafeHost, out var address)
                && !address.IsIPv4MappedToIPv6
                && IPAddress.IsLoopback(address),
            UriHostNameType.Dns => uri.DnsSafeHost.Equals("localhost", StringComparison.OrdinalIgnoreCase)
                || uri.DnsSafeHost.Equals("localhost.", StringComparison.OrdinalIgnoreCase),
            _ => false,
        };
    }

    /// <summary>
    /// Parse a comma-separated list (relays, routes, …) into trimmed, non-empty
    /// entries — for turning an edit-form text box into a list. Comma is the only
    /// separator; surrounding whitespace and newlines are trimmed off each entry.
    /// This matches the mac/linux app's <c>splitCSV</c> exactly so a profile edited
    /// on any platform parses identically (Windows used to also split on spaces and
    /// newlines, which stacked comma-separated relays onto separate lines).
    /// </summary>
    public static List<string> SplitList(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return new List<string>();
        }
        return text
            .Split(',')
            .Select(s => s.Trim())
            .Where(s => s.Length > 0)
            .ToList();
    }
}

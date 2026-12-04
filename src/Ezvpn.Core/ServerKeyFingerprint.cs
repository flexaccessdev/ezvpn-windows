namespace Ezvpn.Core;

/// <summary>
/// The fingerprint of an ezvpn server's authentication key, which a profile
/// pins (<see cref="TunnelProfile.ServerFingerprint"/>): on every connection
/// the server has to prove the key behind it before the client sends its own
/// key or any VPN traffic. The counterpart of the Apple app's
/// <c>ServerFingerprint</c>.
/// </summary>
public static class ServerKeyFingerprint
{
    public const string Prefix = "SHA384:";

    /// <summary>Characters after <see cref="Prefix"/>: 48 bytes in unpadded base64url.</summary>
    public const int EncodedLength = 64;

    /// <summary>
    /// Whether <paramref name="text"/> is a key fingerprint as the core reads
    /// one (<c>flexaccess-keys</c>' <c>Fingerprint</c>, after the trim
    /// <c>parse_fingerprint</c> does): <see cref="Prefix"/> and the SHA-384
    /// hash in unpadded base64url, exactly 64 characters of that alphabet with
    /// no bits left over. That is the only spelling of a fingerprint, so the
    /// check is exact rather than a loose pre-filter.
    /// </summary>
    public static bool IsValid(string? text)
    {
        var trimmed = (text ?? "").Trim();
        if (!trimmed.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return false;
        }
        var encoded = trimmed.AsSpan(Prefix.Length);
        if (encoded.Length != EncodedLength)
        {
            return false;
        }
        foreach (var c in encoded)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c == '-' || c == '_'))
            {
                return false;
            }
        }
        return true;
    }
}

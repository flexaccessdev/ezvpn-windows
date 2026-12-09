using System.Text.Json;

namespace Ezvpn.Core.Interop;

/// <summary>
/// Client auth keypair primitives, via the Rust FFI. A secret key
/// (<c>mldsa87-sec:…</c>, an ML-DSA-87 key) authenticates the tunnel handshake;
/// its public key ID (<c>mldsa87-id:…</c>, the public key's SHA-384 and a checksum)
/// is not a secret — it is what the user adds to the server's
/// <c>authorized_clients</c> file, and it is re-derived from the secret whenever
/// needed rather than stored. The app's
/// named key list lives in <see cref="AuthKeyStore"/>.
///
/// Keys are never generated or parsed in .NET: the shared FlexAccess key format
/// is owned by the Rust side (<c>ezvpn_generate_client_key</c> /
/// <c>ezvpn_client_public_key_id</c>), exactly as in <c>ezvpn-apple</c> and
/// <c>ezvpn-android</c>.
/// </summary>
public static class AuthKey
{
    /// <summary>
    /// A generated keypair: the secret key and its public key ID, both in
    /// their encoded token forms.
    /// </summary>
    public sealed record Keypair(string SecretKey, string PublicKeyId);

    /// <summary>
    /// Room for what the FFI writes about a key: the generated document (the
    /// public key ID, the secret and a date) fits in 512 bytes and the public
    /// key ID alone in 128, so twice the larger leaves margin.
    /// </summary>
    private const int BufferSize = 1024;

    /// <summary>
    /// Generate a fresh ML-DSA-87 keypair, or null if the FFI misbehaved (or the
    /// system RNG was unavailable).
    /// </summary>
    public static Keypair? Generate()
    {
        // On a too-small buffer the FFI writes a truncated prefix of the key
        // document — secret material included — so zero it before it goes back on
        // the heap rather than leaving a partial secret behind.
        var buf = new byte[BufferSize];
        try
        {
            if (EzvpnNative.GenerateClientKey(buf, (nuint)buf.Length) != 1)
            {
                return null;
            }

            using var doc = JsonDocument.Parse(EzvpnNative.ReadCString(buf));
            var secret = doc.RootElement.GetProperty("secret_key").GetString();
            var publicKeyId = doc.RootElement.GetProperty("public_key_id").GetString();
            if (string.IsNullOrEmpty(secret) || string.IsNullOrEmpty(publicKeyId))
            {
                return null;
            }
            return new Keypair(secret, publicKeyId);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return null;
        }
        finally
        {
            Array.Clear(buf);
        }
    }

    /// <summary>
    /// The public key ID of <paramref name="secret"/>, or null when it
    /// is not a valid secret key — which also makes this the validator for
    /// pasted keys. <paramref name="refusal"/> is then the core's reason (a
    /// mistyped character fails the key's checksum, say), which never repeats
    /// the secret; it is null for a blank secret, which the core is not asked
    /// about.
    /// </summary>
    public static string? PublicKeyIdFor(string? secret, out string? refusal)
    {
        refusal = null;
        var trimmed = (secret ?? "").Trim();
        if (trimmed.Length == 0)
        {
            return null;
        }

        // Success writes the ID here, failure the reason.
        var buf = new byte[BufferSize];
        if (EzvpnNative.ClientPublicKeyId(trimmed, buf, (nuint)buf.Length) == 1)
        {
            return EzvpnNative.ReadCString(buf);
        }

        var reason = EzvpnNative.ReadCString(buf);
        refusal = reason.Length == 0 ? null : reason;
        return null;
    }
}

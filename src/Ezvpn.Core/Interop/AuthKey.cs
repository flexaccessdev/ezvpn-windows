using System.Text.Json;

namespace Ezvpn.Core.Interop;

/// <summary>
/// Client auth keypair primitives, via the Rust FFI. A secret key
/// (<c>mldsa87-sec:…</c>, an ML-DSA-87 key) authenticates the tunnel handshake;
/// its authorized-keys entry (<c>mldsa87-sha384:…</c>, the public key's SHA-384)
/// is not a secret — it is what the user puts on the server's
/// <c>authorized_keys</c> file, and it is re-derived from the secret whenever
/// needed rather than stored. The app's
/// named key list lives in <see cref="AuthKeyStore"/>.
///
/// Keys are never generated or parsed in .NET: the shared FlexAccess key format
/// is owned by the Rust side (<c>ezvpn_generate_client_key</c> /
/// <c>ezvpn_client_authorized_key</c>), exactly as in <c>ezvpn-apple</c> and
/// <c>ezvpn-android</c>.
/// </summary>
public static class AuthKey
{
    /// <summary>
    /// A generated keypair: the secret key and its authorized-keys entry, both
    /// in their encoded token forms.
    /// </summary>
    public sealed record Keypair(string SecretKey, string AuthorizedKey);

    /// <summary>
    /// Room for what the FFI writes about a key: the generated document (the
    /// entry, the secret and a date) fits in 512 bytes and the entry alone in
    /// 128, so twice the larger leaves margin.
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
            var authorizedKey = doc.RootElement.GetProperty("authorized_key").GetString();
            if (string.IsNullOrEmpty(secret) || string.IsNullOrEmpty(authorizedKey))
            {
                return null;
            }
            return new Keypair(secret, authorizedKey);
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
    /// The authorized-keys entry of <paramref name="secret"/>, or null when it
    /// is not a valid secret key — which also makes this the validator for
    /// pasted keys.
    /// </summary>
    public static string? AuthorizedKeyFor(string? secret)
    {
        var trimmed = (secret ?? "").Trim();
        if (trimmed.Length == 0)
        {
            return null;
        }

        // Failure writes a diagnostic here instead of the key; the caller only
        // needs "not a valid secret", so it is not read back.
        var buf = new byte[BufferSize];
        return EzvpnNative.ClientAuthorizedKey(trimmed, buf, (nuint)buf.Length) == 1
            ? EzvpnNative.ReadCString(buf)
            : null;
    }
}

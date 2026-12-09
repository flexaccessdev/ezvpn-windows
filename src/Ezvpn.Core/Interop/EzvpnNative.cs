using System.Runtime.InteropServices;
using System.Text;

namespace Ezvpn.Core.Interop;

/// <summary>
/// Raw P/Invoke declarations for <c>ezvpn.dll</c> (see <c>windows/ezvpn.h</c>).
/// Use <see cref="EzvpnSession"/> or <see cref="AuthKey"/> rather than calling
/// these directly.
/// </summary>
internal static partial class EzvpnNative
{
    private const string Dll = "ezvpn";

    [LibraryImport(Dll, EntryPoint = "ezvpn_init_logging")]
    internal static partial void InitLogging();

    /// <summary>The VPN protocol version the library speaks.</summary>
    [LibraryImport(Dll, EntryPoint = "ezvpn_protocol_version")]
    internal static partial ushort ProtocolVersion();

    /// <summary>
    /// Generate a fresh client keypair, written to <paramref name="outBuf"/> as
    /// <c>{"created":…,"public_key_id":"mldsa87-id:…","secret_key":"mldsa87-sec:…"}</c>.
    /// Returns 1 on success, 0 if generation failed or the buffer was too small —
    /// in which case the buffer holds a truncated prefix of the document,
    /// <em>secret material included</em>, and must be zeroed.
    /// </summary>
    [LibraryImport(Dll, EntryPoint = "ezvpn_generate_client_key")]
    internal static partial int GenerateClientKey(byte[] outBuf, nuint outLen);

    /// <summary>
    /// Derive the public key ID (<c>mldsa87-id:…</c>, 81 bytes) of a
    /// secret key, which the core trims first. Returns 1 with the ID in
    /// <paramref name="outBuf"/>; <see cref="SecretKeyMistyped"/> or
    /// <see cref="SecretKeyMalformed"/> for text that is not a key, with a
    /// message that repeats nothing of it; and 0 for anything that says
    /// nothing about the key (the key library failing on a well-formed one,
    /// with a message, or a buffer too small for the ID).
    /// </summary>
    [LibraryImport(Dll, EntryPoint = "ezvpn_client_public_key_id", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int ClientPublicKeyId(string secretKey, byte[] outBuf, nuint outLen);

    /// <summary><c>EZVPN_SECRET_KEY_MISTYPED</c>: a secret key's shape whose checksum does not match.</summary>
    internal const int SecretKeyMistyped = 2;

    /// <summary><c>EZVPN_SECRET_KEY_MALFORMED</c>: not a secret key.</summary>
    internal const int SecretKeyMalformed = 3;

    /// <summary><c>on_event</c> code: an attempt failed or the session was lost; retrying. Message: the error.</summary>
    internal const int EventReconnecting = 1;

    /// <summary><c>on_event</c> code: the tunnel is up (first connection or a reconnect).</summary>
    internal const int EventConnected = 2;

    /// <summary><c>on_event</c> code (final): the run loop ended and will not try again. Message: the reason, or null.</summary>
    internal const int EventEnded = 3;

    /// <summary>
    /// Start the client. Returns an opaque handle (or <see cref="IntPtr.Zero"/>
    /// on setup failure, in which case <paramref name="outBuf"/> holds a
    /// NUL-terminated UTF-8 error message). <paramref name="onEvent"/> is called
    /// from library threads with <paramref name="ctx"/> and an <c>Event*</c> code
    /// until <c>ezvpn_stop</c>, which waits out a call in progress.
    /// </summary>
    [LibraryImport(Dll, EntryPoint = "ezvpn_start", StringMarshalling = StringMarshalling.Utf8)]
    internal static unsafe partial IntPtr Start(
        string configJson,
        delegate* unmanaged[Cdecl]<IntPtr, int, IntPtr, void> onEvent,
        IntPtr ctx,
        byte[] outBuf,
        nuint outLen);

    /// <summary>
    /// Write the status JSON into <paramref name="outBuf"/>. Returns 1 (full), 0
    /// (buffer too small; retry larger), or -1 (null handle).
    /// </summary>
    [LibraryImport(Dll, EntryPoint = "ezvpn_status")]
    internal static partial int Status(IntPtr handle, byte[] outBuf, nuint outLen);

    /// <summary>
    /// Write the connection-path JSON (every path plus custom-relay health) into
    /// <paramref name="outBuf"/>. Makes a <c>/healthz</c> request per custom
    /// relay, so call it on demand, not on the poll timer. Returns 1 (full), 0
    /// (buffer too small; retry larger), or -1 (null handle).
    /// </summary>
    [LibraryImport(Dll, EntryPoint = "ezvpn_conn_path")]
    internal static partial int ConnPath(IntPtr handle, byte[] outBuf, nuint outLen);

    [LibraryImport(Dll, EntryPoint = "ezvpn_stop")]
    internal static partial void Stop(IntPtr handle);

    /// <summary>Decode a NUL-terminated UTF-8 output buffer into a string.</summary>
    internal static string ReadCString(byte[] buf)
    {
        var len = Array.IndexOf(buf, (byte)0);
        if (len < 0)
        {
            len = buf.Length;
        }
        return Encoding.UTF8.GetString(buf, 0, len);
    }
}

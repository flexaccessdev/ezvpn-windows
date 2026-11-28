namespace Ezvpn.Core.Interop;

/// <summary>
/// What the loaded <c>ezvpn.dll</c> reports about itself.
/// </summary>
public static class CoreInfo
{
    /// <summary>
    /// The VPN protocol version the library speaks, read from the DLL itself, so
    /// a local core build (EZVPN_LOCAL_DLL) reports its own. A client reaches a
    /// server only when this matches the server's <c>ezvpn --version</c>
    /// ("ezvpn 0.0.77 (protocol 8)"), whatever the two core releases are.
    /// </summary>
    public static int ProtocolVersion => EzvpnNative.ProtocolVersion();
}

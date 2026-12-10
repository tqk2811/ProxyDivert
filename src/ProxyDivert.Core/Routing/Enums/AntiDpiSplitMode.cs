namespace ProxyDivert.Core.Routing.Enums;

// How the anti-DPI TLS switch breaks up the ClientHello around its SNI host name. Mirrors
// TqkLibrary.Proxy.Enums.TlsSplitMode, kept apart so the configuration model does not depend on
// the proxy library; the builders map one onto the other.
public enum AntiDpiSplitMode
{
    // One unchanged TLS record written in pieces, so the name crosses several TCP segments.
    // Every server takes it; the default.
    TcpSegments = 0,

    // The ClientHello re-framed into several TLS records. Some servers (seen on Azure-fronted
    // hosts) never answer a ClientHello split this way.
    TlsRecords = 1,
}

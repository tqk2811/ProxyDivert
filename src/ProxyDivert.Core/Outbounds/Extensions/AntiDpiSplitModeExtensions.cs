using System;
using ProxyDivert.Core.Routing.Enums;
using TqkLibrary.Proxy.Enums;

namespace ProxyDivert.Core.Outbounds.Extensions;

// The configuration's split mode as the proxy library takes it.
public static class AntiDpiSplitModeExtensions
{
    public static TlsSplitMode ToTlsSplitMode(this AntiDpiSplitMode mode) => mode switch
    {
        AntiDpiSplitMode.TcpSegments => TlsSplitMode.TcpSegments,
        AntiDpiSplitMode.TlsRecords => TlsSplitMode.TlsRecords,
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, null),
    };
}

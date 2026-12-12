using System.Net;
using System.Net.Http;
using System.Net.Sockets;

namespace Dev.Integrations.Runner;

/// <summary>
/// The connection of the runner client checks the address the name RESOLVES to, not the name (SEC-06, base/LESSONS.md "Plain http was allowed for a name"): never "any", multicast, link-local (169.254/16, fe80::/10, where cloud metadata lives) or 0/8; loopback and
/// private ranges stay allowed (the runner is on the internal network). The check is made on the address the socket then connects to, so a name that changes its answer between check and use (DNS rebinding) gets no second chance.
/// The base's own helper is internal to the base, so this is a stopgap copy of its rule (CODE-07, the base chief chat is told).
/// </summary>
public static class RunnerGuard
{
    /// <summary>The IPv4 address an IPv6 address carries (mapped, NAT64, IPv4-compatible), else the address itself.</summary>
    public static IPAddress Unwrap(IPAddress a)
    {
        if (a.IsIPv4MappedToIPv6) return a.MapToIPv4();
        if (a.AddressFamily != AddressFamily.InterNetworkV6) return a;
        var b = a.GetAddressBytes();
        var nat64 = b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xff && b[3] == 0x9b && (b[4..12].All(x => x == 0) || (b[4] == 0x00 && b[5] == 0x01));
        var compatible = b[..12].All(x => x == 0) && !(b[12] == 0 && b[13] == 0 && b[14] == 0 && b[15] <= 1);
        return nat64 || compatible ? new IPAddress(b[12..16]) : a;
    }

    /// <summary>Whether the client may connect to the address at all.</summary>
    public static bool Allowed(IPAddress address)
    {
        var a = Unwrap(address);
        if (a.Equals(IPAddress.Any) || a.Equals(IPAddress.IPv6Any) || a.IsIPv6Multicast || a.IsIPv6LinkLocal) return false;
        var b = a.GetAddressBytes();
        if (a.AddressFamily == AddressFamily.InterNetwork) return !(b[0] == 0 || (b[0] == 169 && b[1] == 254) || b[0] >= 224);
        return !(b[0] == 0xfd && b[1] == 0x00 && b[2] == 0x0e && b[3] == 0xc2);     // the metadata range of AWS inside the private IPv6 range
    }

    /// <summary>The handler of the named client: no redirect, no proxy, no cookies, a short connect time, a cap on the answer headers, and the guarded connection.</summary>
    public static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false, UseProxy = false, UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(5), MaxResponseHeadersLength = 16,     // in KiB
        ConnectCallback = GuardedConnectAsync,
    };

    public static async ValueTask<Stream> GuardedConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var host = context.DnsEndPoint.Host;
        var resolved = await Dns.GetHostAddressesAsync(host, ct);
        var addresses = resolved.Where(Allowed).ToArray();
        if (addresses.Length == 0) throw new HttpRequestException("The address of the runner is not allowed.");
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try { await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, ct); return new NetworkStream(socket, ownsSocket: true); }
        catch { socket.Dispose(); throw; }
    }
}

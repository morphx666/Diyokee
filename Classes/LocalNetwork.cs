using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Diyokee;

public static class LocalNetwork {
    // This computer's name, bare; add .local for what the rest of the network looks it up by.
    public static string HostName => Dns.GetHostName().Split('.')[0].ToLowerInvariant();

    // The address another device on the LAN reaches this computer at: the IPv4 address of the first
    // adapter that is up and has a gateway, which leaves out loopback and the virtual switches that
    // have no route out. Null when there is none - this computer is then only reachable from itself.
    public static string? FindHost() {
        try {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up
                         && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .Select(n => n.GetIPProperties())
                .Where(p => p.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork
                                                     && !g.Address.Equals(IPAddress.Any)))
                .SelectMany(p => p.UnicastAddresses)
                .Select(a => a.Address)
                .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a))
                ?.ToString();
        } catch {
            return null;
        }
    }

    // The same URL with localhost replaced by that address, so it can be opened from another device
    // too. A host somebody chose is left alone, and so is localhost when there is no network.
    public static string Reachable(string url) {
        if(!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) || !uri.IsLoopback) return url;
        return FindHost() is string host ? $"{uri.Scheme}://{host}:{uri.Port}" : url;
    }
}

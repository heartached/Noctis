using System.Net;
using System.Net.Sockets;

namespace Noctis.Services.Server;

/// <summary>
/// Which client addresses count as "this home network" for the desktop-hosted server
/// (<see cref="NoctisServer.PrivateClientsOnly"/>): loopback, RFC 1918, link-local, IPv6
/// unique-local, and 100.64.0.0/10 (carrier-grade NAT — Tailscale hands out these, so a phone
/// on the owner's tailnet still reaches the PC). IPv4-mapped IPv6 is judged as its IPv4 form.
/// <see cref="IsPrivate"/> judges an address alone; the server's per-connection rule is
/// <see cref="IsHomeClient"/>, which takes 100.64.0.0/10 only over this PC's VPN tunnel.
/// </summary>
public static class ClientAddressPolicy
{
    public static bool IsPrivate(IPAddress? address)
    {
        if (address is null) return false;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address)) return true;
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
            return address.IsIPv6LinkLocal || address.IsIPv6UniqueLocal || address.IsIPv6SiteLocal;
        if (address.AddressFamily != AddressFamily.InterNetwork) return false;

        var b = address.GetAddressBytes();
        return b[0] == 10
            || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
            || (b[0] == 192 && b[1] == 168)
            || (b[0] == 169 && b[1] == 254)
            || (b[0] == 100 && b[1] >= 64 && b[1] <= 127);
    }

    /// <summary>
    /// The home-network rule for one connection (<see cref="NoctisServer.PrivateClientsOnly"/>).
    /// 100.64.0.0/10 and Tailscale's fd7a:115c:a1e0::/48 are a tailnet only when the connection
    /// arrived on an address of this computer's own VPN tunnel adapter
    /// (<paramref name="isTunnelAddress"/>, see <see cref="VpnInterfaces"/>). A PC whose ordinary
    /// Wi-Fi/Ethernet holds a carrier-assigned 100.64 address (carrier-grade NAT) shares that
    /// range with the carrier's other customers, so those clients are refused. Every other
    /// address is judged by <see cref="IsPrivate"/> alone, as before.
    /// </summary>
    public static bool IsHomeClient(IPAddress? remote, IPAddress? local, Func<IPAddress, bool> isTunnelAddress)
    {
        if (remote is null || !IsPrivate(remote)) return false;
        if (!IsSharedVpnRange(remote)) return true;
        if (local is null) return false;
        if (local.IsIPv4MappedToIPv6) local = local.MapToIPv4();
        try { return isTunnelAddress(local); }
        catch { return false; }
    }

    /// <summary>100.64.0.0/10 (carrier-grade NAT, also Tailscale's IPv4 range) and Tailscale's
    /// IPv6 range fd7a:115c:a1e0::/48: private only when they come over a tunnel.</summary>
    public static bool IsSharedVpnRange(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var b = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork) return b[0] == 100 && b[1] >= 64 && b[1] <= 127;
        return address.AddressFamily == AddressFamily.InterNetworkV6
               && b[0] == 0xfd && b[1] == 0x7a && b[2] == 0x11 && b[3] == 0x5c && b[4] == 0xa1 && b[5] == 0xe0;
    }
}

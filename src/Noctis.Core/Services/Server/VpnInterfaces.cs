using System.Net;
using System.Net.NetworkInformation;

namespace Noctis.Services.Server;

/// <summary>
/// Which of this computer's addresses belong to a VPN tunnel adapter (Tailscale, WireGuard and
/// the like), for <see cref="ClientAddressPolicy.IsHomeClient"/>. Recognised by what each OS
/// reports: an adapter of type Tunnel, a name or description naming Tailscale, WireGuard
/// or Wintun (Windows: "Tailscale" / "Tailscale Tunnel"), or a macOS "utun" or Linux
/// "tailscale", "wg" or "tun" interface name. An ordinary Wi-Fi, Ethernet or cellular adapter
/// is never one, and neither is a PPP adapter by its type alone: PPP (PPPoE on DSL, a mobile
/// broadband dongle) is how a PC without a router of its own gets a carrier's 100.64 address.
/// </summary>
public static class VpnInterfaces
{
    /// <summary>One adapter as NetworkInterface describes it (tests pass their own tables).</summary>
    public sealed record Adapter(string Name, string Description, NetworkInterfaceType Type, IReadOnlyList<IPAddress> Addresses);

    private static readonly string[] TunnelWords = { "tailscale", "wireguard", "wintun" };
    private static readonly string[] TunnelNamePrefixes = { "utun", "tailscale", "wg", "tun" };

    /// <summary>The adapter is a VPN tunnel by its type or its name.</summary>
    public static bool IsTunnel(Adapter adapter)
    {
        if (adapter.Type == NetworkInterfaceType.Tunnel) return true;
        if (TunnelWords.Any(w => adapter.Name.Contains(w, StringComparison.OrdinalIgnoreCase)
                                 || adapter.Description.Contains(w, StringComparison.OrdinalIgnoreCase))) return true;
        return adapter.Type is not (NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211
                   or NetworkInterfaceType.Wwanpp or NetworkInterfaceType.Wwanpp2)
               && TunnelNamePrefixes.Any(p => adapter.Name.StartsWith(p, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary><paramref name="local"/> is an address of a tunnel adapter in <paramref name="adapters"/>.</summary>
    public static bool IsTunnelAddress(IPAddress local, IEnumerable<Adapter> adapters)
    {
        var wanted = Plain(local);
        return adapters.Any(a => IsTunnel(a) && a.Addresses.Any(x => Plain(x).Equals(wanted)));
    }

    /// <summary>IPv4-mapped as IPv4, IPv6 without its scope id, so an adapter's address and a
    /// socket's compare equal.</summary>
    private static IPAddress Plain(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) return address.MapToIPv4();
        return address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 && address.ScopeId != 0
            ? new IPAddress(address.GetAddressBytes())
            : address;
    }

    private static readonly TimeSpan CacheAge = TimeSpan.FromSeconds(30);
    private static readonly object Gate = new();
    private static (DateTime At, IReadOnlyList<Adapter> Adapters)? _cache;

    /// <summary>This computer's adapters that are up, re-read at most every 30 s (asked only for
    /// connections from the shared VPN ranges, but a tunnel can come and go).</summary>
    public static IReadOnlyList<Adapter> Current()
    {
        lock (Gate)
        {
            if (_cache is { } c && DateTime.UtcNow - c.At < CacheAge) return c.Adapters;
        }
        var list = new List<Adapter>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus is not (OperationalStatus.Up or OperationalStatus.Unknown)) continue;
                list.Add(new Adapter(nic.Name ?? "", nic.Description ?? "", nic.NetworkInterfaceType,
                    nic.GetIPProperties().UnicastAddresses.Select(u => u.Address).ToList()));
            }
        }
        catch (NetworkInformationException) { /* no adapter list: nothing counts as a tunnel */ }
        lock (Gate) _cache = (DateTime.UtcNow, list);
        return list;
    }

    /// <summary><paramref name="local"/> is an address of one of this computer's tunnel adapters.</summary>
    public static bool IsTunnelAddress(IPAddress local) => IsTunnelAddress(local, Current());
}

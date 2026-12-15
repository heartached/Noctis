using System.Net;
using System.Net.NetworkInformation;
using Noctis.Services.Server;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// The home-network rule and 100.64.0.0/10 (and Tailscale's fd7a:115c:a1e0::/48): those addresses
/// are a tailnet when they arrive over this computer's Tailscale (or other VPN tunnel) adapter,
/// and a carrier's network when this PC holds such an address on its ordinary Wi-Fi/Ethernet
/// (carrier-grade NAT, other customers of the carrier on the same segment). Only the first is
/// a home client. The interface tables here stand in for NetworkInterface.
/// </summary>
public class ClientAddressTunnelTests
{
    private static readonly IPAddress Phone = IPAddress.Parse("100.101.102.103");

    private static VpnInterfaces.Adapter Tailscale(string address, string name = "Tailscale", string description = "Tailscale Tunnel",
        NetworkInterfaceType type = NetworkInterfaceType.Unknown)
        => new(name, description, type, new[] { IPAddress.Parse(address) });

    private static VpnInterfaces.Adapter WiFi(string address)
        => new("Wi-Fi", "Intel(R) Wi-Fi 6 AX200 160MHz", NetworkInterfaceType.Wireless80211, new[] { IPAddress.Parse(address) });

    private static bool Allowed(IPAddress remote, string local, params VpnInterfaces.Adapter[] table)
        => ClientAddressPolicy.IsHomeClient(remote, IPAddress.Parse(local), a => VpnInterfaces.IsTunnelAddress(a, table));

    [Fact]
    public void TailscaleClient_OverTheTailscaleAdapter_IsAccepted()
    {
        Assert.True(Allowed(Phone, "100.90.1.2", WiFi("192.168.1.20"), Tailscale("100.90.1.2")));
        // macOS (utun) and Linux (tailscale0) names, whatever type the OS reports.
        Assert.True(Allowed(Phone, "100.90.1.2", Tailscale("100.90.1.2", "utun4", "utun4")));
        Assert.True(Allowed(Phone, "100.90.1.2", Tailscale("100.90.1.2", "tailscale0", "tailscale0")));
        // Any adapter the OS itself calls a tunnel (WireGuard, other VPNs).
        Assert.True(Allowed(Phone, "100.90.1.2", Tailscale("100.90.1.2", "wg0", "wg0", NetworkInterfaceType.Tunnel)));
    }

    [Fact]
    public void CarrierNatClient_OnThePcsOwnWiFi_IsRefused()
    {
        // The PC's Wi-Fi itself has a carrier 100.64 address: another customer at 100.101.x.
        Assert.False(Allowed(Phone, "100.70.8.9", WiFi("100.70.8.9")));
        // A Tailscale adapter elsewhere on the PC does not open the Wi-Fi address.
        Assert.False(Allowed(Phone, "100.70.8.9", WiFi("100.70.8.9"), Tailscale("100.90.1.2")));
        // Local address unknown or on no adapter: refused.
        Assert.False(ClientAddressPolicy.IsHomeClient(Phone, null, _ => true));
        Assert.False(Allowed(Phone, "100.70.8.9"));
    }

    /// <summary>PPP is how a PC without its own router gets a carrier address (PPPoE on DSL, a
    /// mobile broadband dongle): a 100.64 address there is the carrier's, not a tailnet.</summary>
    [Fact]
    public void CarrierAddress_OnAPppAdapter_IsRefused_AndNotOffered()
    {
        var ppp = new VpnInterfaces.Adapter("Broadband Connection", "WAN Miniport (PPPOE)", NetworkInterfaceType.Ppp, new[] { IPAddress.Parse("100.70.8.9") });
        Assert.False(Allowed(Phone, "100.70.8.9", ppp));
        Assert.Empty(LanAddresses.Order("100.70.8.9", new[] { (IPAddress.Parse("100.70.8.9"), true) },
            a => VpnInterfaces.IsTunnelAddress(a, new[] { ppp })));
    }

    /// <summary>A Windows VPN of type PPP on an ordinary private range still works: the plain rule takes it.</summary>
    [Fact]
    public void PppVpn_WithAPrivateRange_IsStillAccepted()
    {
        var vpn = new VpnInterfaces.Adapter("Office VPN", "WAN Miniport (SSTP)", NetworkInterfaceType.Ppp, new[] { IPAddress.Parse("10.8.0.5") });
        Assert.True(Allowed(IPAddress.Parse("10.8.0.9"), "10.8.0.5", vpn));
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("10.1.2.3")]
    [InlineData("172.16.0.9")]
    [InlineData("192.168.1.20")]
    [InlineData("169.254.3.4")]
    [InlineData("::ffff:192.168.1.20")]
    [InlineData("fe80::1")]
    [InlineData("fd12:3456::1")]
    public void OrdinaryPrivateRanges_AreUnchanged_WhateverTheAdapter(string client)
        => Assert.True(Allowed(IPAddress.Parse(client), "192.168.1.20", WiFi("192.168.1.20")));

    [Theory]
    [InlineData("8.8.8.8")]
    [InlineData("172.32.0.9")]
    [InlineData("100.128.0.1")]
    [InlineData("2001:4860:4860::8888")]
    public void PublicAddresses_StayRefused_EvenOverATunnel(string client)
        => Assert.False(Allowed(IPAddress.Parse(client), "100.90.1.2", Tailscale("100.90.1.2")));

    [Fact]
    public void TailscaleIpv6_IsTreatedLikeItsIpv4Range()
    {
        var phone6 = IPAddress.Parse("fd7a:115c:a1e0::1234");
        Assert.True(Allowed(phone6, "fd7a:115c:a1e0::99", Tailscale("fd7a:115c:a1e0::99")));
        Assert.False(Allowed(phone6, "fd12::5", new VpnInterfaces.Adapter("Ethernet", "Realtek", NetworkInterfaceType.Ethernet, new[] { IPAddress.Parse("fd12::5") })));
    }

    [Fact]
    public void Ipv4MappedLocalAddress_IsMatchedAsIpv4()
        => Assert.True(Allowed(IPAddress.Parse("::ffff:100.101.102.103"), "::ffff:100.90.1.2", Tailscale("100.90.1.2")));

    /// <summary>The QR offers no address the rule would refuse: a carrier 100.64 address on the
    /// Wi-Fi is left out; a Tailscale primary (an exit node) stays.</summary>
    [Fact]
    public void PairingAddresses_LeaveOutACarrierAddress()
    {
        var candidates = new (IPAddress, bool)[] { (IPAddress.Parse("100.70.8.9"), true), (IPAddress.Parse("192.168.1.20"), true) };
        Assert.Equal(new[] { "192.168.1.20" }, LanAddresses.Order("100.70.8.9", candidates, _ => false));
        Assert.Equal(new[] { "100.90.1.2", "192.168.1.20" },
            LanAddresses.Order("100.90.1.2", candidates, a => a.Equals(IPAddress.Parse("100.90.1.2"))));
    }
}

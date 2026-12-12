using System.Globalization;
using System.Net;

namespace Noctis.Services.Server;

/// <summary>
/// The computer's optional public address (owner 12-12, from Halil's 5G post on Discord): the
/// https address of a reverse proxy the owner runs in front of Noctis (Caddy, nginx, a tunnel),
/// typed in Settings › Account &amp; Devices and carried by the pairing QR code, so a phone
/// away from home can still reach the library.
/// <para>
/// It is the one address the phone does not pin: a proxy shows its own certificate (Let's
/// Encrypt renews it every few weeks), so the phone trusts it the way a browser does, by a
/// certificate a public authority issued for that name. That only means something for a
/// name, so the address must be a public domain name over https: never an IP address, a
/// home-network name, another scheme, a path, a query or a user name.
/// </para>
/// </summary>
public static class PublicServerAddress
{
    /// <summary>Longest domain name the DNS allows.</summary>
    public const int MaxHostLength = 253;

    /// <summary>
    /// "music.example.com", "https://music.example.com/", "music.example.com:8443" →
    /// "https://music.example.com" / "https://music.example.com:8443" (lower case, 443 left
    /// out). False for anything that is not exactly a public https name with an optional port.
    /// </summary>
    public static bool TryNormalize(string? text, out string url)
    {
        url = string.Empty;
        var s = (text ?? string.Empty).Trim();
        if (s.Length == 0 || s.Length > MaxHostLength + 16) return false;
        var scheme = s.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0)
        {
            if (!s[..scheme].Equals("https", StringComparison.OrdinalIgnoreCase)) return false;
            s = s[(scheme + 3)..];
        }
        if (s.EndsWith('/')) s = s[..^1];
        if (s.Length == 0 || s.IndexOfAny(['/', '?', '#', '@', '\\', ' ', '[', ']']) >= 0) return false;

        var host = s;
        var port = 443;
        var colon = s.IndexOf(':');
        if (colon >= 0)
        {
            host = s[..colon];
            var digits = s[(colon + 1)..];
            if (digits.Length is 0 or > 5 || !digits.All(char.IsAsciiDigit)
                || !int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out port) || port is < 1 or > 65535)
                return false;
        }
        host = host.TrimEnd('.').ToLowerInvariant();
        if (!IsPublicName(host)) return false;
        url = port == 443 ? $"https://{host}" : $"https://{host}:{port.ToString(CultureInfo.InvariantCulture)}";
        return true;
    }

    /// <summary>A domain name of at least two labels (letters, digits, hyphens), not an IP
    /// address and not a name only a home network resolves.</summary>
    public static bool IsPublicName(string host)
    {
        if (host.Length is 0 or > MaxHostLength || !host.Contains('.')) return false;
        if (IPAddress.TryParse(host, out _)) return false;
        var labels = host.Split('.');
        foreach (var label in labels)
        {
            if (label.Length is 0 or > 63 || label[0] == '-' || label[^1] == '-') return false;
            if (!label.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')) return false;
        }
        // A top-level name is never all digits ("10.0.0.5" is caught above; "1.2.3" here).
        if (labels[^1].All(char.IsAsciiDigit)) return false;
        foreach (var suffix in HomeSuffixes)
            if (host.EndsWith(suffix, StringComparison.Ordinal)) return false;
        return true;
    }

    private static readonly string[] HomeSuffixes =
        [".local", ".lan", ".home", ".home.arpa", ".internal", ".localdomain", ".localhost", ".fritz.box"];

    /// <summary>The address as the QR code carries it: without "https://".</summary>
    public static string ToCompact(string url) => url.StartsWith("https://", StringComparison.Ordinal) ? url["https://".Length..] : url;
}

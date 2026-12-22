using System.Net;
using System.Net.Sockets;

namespace Noctis.Mobile.Services.Account;

/// <summary>
/// Finding a computer this device is signed in to after its address changed (a router handing it
/// a new one), for the phone and for a linked computer. The computer announces itself nowhere (no
/// mDNS, no broadcast), so the other addresses of a home network are asked on the same port, with
/// the same no-credential ping a first sign-in sends. Only an answer that shows the pinned
/// certificate counts: another computer, or anything else on the network, is never taken and is
/// sent nothing but that ping.
/// </summary>
internal static class NoctisNearbySearch
{
    /// <summary>The first of <paramref name="candidates"/> where the computer with the pinned
    /// certificate answers; null when none does.</summary>
    /// <param name="probeTimeout">How long one address may take: on a home network a computer
    /// answers in milliseconds, and an address with nothing at it is given up on quickly.</param>
    public static async Task<string?> FindAsync(NoctisHandlerFactory handlers, IEnumerable<string> candidates, string fingerprint,
        TimeSpan probeTimeout, int probesAtOnce, CancellationToken ct)
    {
        using var found = CancellationTokenSource.CreateLinkedTokenSource(ct);
        string? match = null;
        try
        {
            await Parallel.ForEachAsync(candidates, new ParallelOptions { MaxDegreeOfParallelism = probesAtOnce, CancellationToken = found.Token },
                async (url, token) =>
                {
                    if (!await AnswersAsync(handlers, url, fingerprint, probeTimeout, token).ConfigureAwait(false)) return;
                    if (Interlocked.CompareExchange(ref match, url, null) == null) found.Cancel();
                }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Cancelled by the match.
        }
        return match;
    }

    /// <summary>The computer with the pinned certificate answers at <paramref name="url"/>.</summary>
    public static async Task<bool> AnswersAsync(NoctisHandlerFactory handlers, string url, string fingerprint, TimeSpan timeout, CancellationToken ct)
    {
        using var probe = CancellationTokenSource.CreateLinkedTokenSource(ct);
        probe.CancelAfter(timeout);
        try
        {
            var seen = await NoctisServerClient.ProbeFingerprintAsync(handlers, url, probe.Token).ConfigureAwait(false);
            return Hex(seen) == Hex(fingerprint);
        }
        catch (Exception ex) when (ex is NoctisServerException or OperationCanceledException or HttpRequestException)
        {
            return false;
        }
    }

    /// <summary>
    /// The addresses worth asking: for each saved address on a private (or loopback) IPv4 network,
    /// the rest of its /24 on the same scheme and port, saved addresses themselves left out. A
    /// name ("studio-pc.lan"), a public address or IPv6 gives none: there is no small neighbourhood
    /// to ask. <paramref name="alsoAround"/> adds the /24 around each of these private IPv4
    /// addresses (this device's own, after it moved to another network) on the first saved
    /// address's scheme and port.
    /// </summary>
    public static IEnumerable<string> Addresses(IEnumerable<string> saved, IEnumerable<string>? alsoAround = null)
    {
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var nets = new List<(string Scheme, byte A, byte B, byte C, int Port)>();
        (string Scheme, int Port)? first = null;
        void Add(string scheme, string host, int port)
        {
            if (!IPAddress.TryParse(host, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork) return;
            var b = ip.GetAddressBytes();
            if (!IsLan(b)) return;
            var net = (scheme, b[0], b[1], b[2], port);
            if (!nets.Contains(net)) nets.Add(net);
        }
        foreach (var url in saved)
        {
            known.Add(url);
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) continue;
            first ??= (uri.Scheme, uri.Port);
            Add(uri.Scheme, uri.Host, uri.Port);
        }
        if (first is { } like)
            foreach (var own in alsoAround ?? Array.Empty<string>())
            {
                known.Add($"{like.Scheme}://{own}:{like.Port}"); // this device itself
                Add(like.Scheme, own, like.Port);
            }
        foreach (var (scheme, a, b, c, port) in nets)
            for (var d = 1; d <= 254; d++)
            {
                var url = $"{scheme}://{a}.{b}.{c}.{d}:{port}";
                if (known.Add(url)) yield return url;
            }
    }

    /// <summary>10/8, 172.16/12, 192.168/16, and 127/8 (the tests' computer).</summary>
    private static bool IsLan(byte[] b) =>
        b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168) || b[0] == 127;

    private static string Hex(string? fingerprint) =>
        new((fingerprint ?? string.Empty).Where(char.IsAsciiHexDigit).Select(char.ToUpperInvariant).ToArray());
}

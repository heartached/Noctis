using Noctis.Services;

namespace Noctis.Mobile.Services.Account;

/// <summary>
/// Finding the computer again after its address changed (a router handing it a new one): the
/// QR code's addresses are all the phone knows, and when none of them answers the computer is
/// most likely on the same network under another number. The computer announces itself nowhere
/// (no mDNS, no broadcast), so the phone asks the other addresses of the networks it already
/// knows (the /24 around each saved private address, on the same port), the same no-credential
/// ping a first sign-in sends. Only an answer that shows the pinned certificate counts, exactly
/// as for the saved addresses: another computer, or anything else on the network, is never
/// taken and is sent nothing but that ping.
/// </summary>
public sealed partial class NoctisAccountService
{
    /// <summary>A search runs at most this often: Remote asks again every few seconds while the
    /// computer cannot be reached, and a whole network's worth of pings each time is too many.</summary>
    internal static TimeSpan NearbySearchInterval { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>How long one address may take to answer the ping: on a home network the computer
    /// answers in milliseconds, and an address with nothing at it is given up on quickly.</summary>
    internal static TimeSpan NearbyProbeTimeout { get; set; } = TimeSpan.FromSeconds(2);

    private const int NearbyProbesAtOnce = 32;

    private long _lastNearbySearch = long.MinValue;

    /// <summary>The first nearby address where the pinned computer answers; null when none does,
    /// when the saved addresses are not on a private network, or when a search ran too recently.</summary>
    private async Task<string?> FindNearbyAsync(NoctisAccount account, CancellationToken ct)
    {
        var candidates = NearbyAddresses(account.OtherServerUrls.Prepend(account.ServerUrl)).ToList();
        if (candidates.Count == 0) return null;
        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref _lastNearbySearch);
        if (last != long.MinValue && now - last < NearbySearchInterval.TotalMilliseconds) return null;
        if (Interlocked.CompareExchange(ref _lastNearbySearch, now, last) != last) return null;   // another search just began

        DebugLog.Write("Account", $"no saved address answers; asking {candidates.Count} nearby addresses");
        var match = await NoctisNearbySearch.FindAsync(_handlerFactory, candidates, account.Fingerprint,
            NearbyProbeTimeout, NearbyProbesAtOnce, ct).ConfigureAwait(false);
        DebugLog.Write("Account", match is null ? "the computer is not at any nearby address" : "found the computer at a nearby address");
        return match;
    }

    /// <summary>The rest of each saved private address's network (<see cref="NoctisNearbySearch.Addresses"/>);
    /// asking outside the home network is not this phone's business.</summary>
    internal static IEnumerable<string> NearbyAddresses(IEnumerable<string> saved) => NoctisNearbySearch.Addresses(saved);
}

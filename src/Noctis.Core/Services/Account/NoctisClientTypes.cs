using System.Net.Http;
using System.Security.Cryptography.X509Certificates;

namespace Noctis.Mobile.Services.Account;

// The client side of a Noctis Server sign-in, shared by the phone app and a desktop that syncs
// with another computer (ComputerLinkService). Kept in the namespace the phone code has always
// used, so neither side needs new usings.

/// <summary>Whether the computer's Last.fm and ListenBrainz are signed in and on, and its "Don't
/// scrobble" songs, albums and artists (ScrobbleExclusionKeys; null from a computer that does not
/// send them), which the phone leaves out when it sends its plays itself.</summary>
public sealed record ComputerScrobbling(bool LastFm, bool ListenBrainz, string[]? Excluded = null)
{
    /// <summary>Keys sent at most (a list far past any real one is cut there).</summary>
    public const int MaxExcluded = 20_000;

    /// <summary>A key longer than this is not a real one ("artist:" and a long name fit).</summary>
    public const int MaxExcludedKeyLength = 600;

    /// <summary>The same services and the same keys (a record compares an array by reference).</summary>
    public bool Equals(ComputerScrobbling? other) =>
        other is not null && LastFm == other.LastFm && ListenBrainz == other.ListenBrainz
        && (Excluded ?? Array.Empty<string>()).SequenceEqual(other.Excluded ?? Array.Empty<string>())
        && (Excluded is null) == (other.Excluded is null);

    public override int GetHashCode() => HashCode.Combine(LastFm, ListenBrainz, Excluded?.Length ?? -1);
}

/// <summary>
/// A play's scrobble verdict, sent with it to the computer (noctisScrobble=). The phone records a
/// play when it starts, before it knows whether it will count, so the verdict follows later.
/// </summary>
public enum PlayScrobble
{
    /// <summary>Passed the rule in Through Computer mode: the computer sends it on.</summary>
    Computer,
    /// <summary>Passed the rule in From This Phone mode: the phone sent it (or chose not to); never again.</summary>
    Phone,
    /// <summary>Did not pass the rule (skipped, too short): counted only.</summary>
    No,
}

/// <summary>The words noctisScrobble= carries.</summary>
public static class PlayScrobbleWire
{
    /// <summary>Held: the verdict is not in yet (never sent).</summary>
    public const string Pending = "pending";

    public static string Of(PlayScrobble verdict) => verdict switch
    {
        PlayScrobble.Computer => "computer",
        PlayScrobble.Phone => "phone",
        _ => "no",
    };
}

/// <summary>Why a server call failed, for the UI to word.</summary>
public enum NoctisErrorKind
{
    Unreachable,
    /// <summary>The certificate no longer matches the pinned fingerprint.</summary>
    CertificateChanged,
    BadCredentials,
    /// <summary>Too many failed sign-ins; retry later.</summary>
    LockedOut,
    /// <summary>Sync is turned off on the desktop (Subsonic error 50).</summary>
    SyncDisabled,
    /// <summary>The device key was revoked or is unknown.</summary>
    SignedOut,
    InvalidAddress,
    Server,
    /// <summary>The phone is too full to download more (a reserve is always left free).</summary>
    StorageFull,
    /// <summary>The desktop lists the song but its file is gone from the computer (download error 70).</summary>
    FileMissing,
    /// <summary>First contact: something answered at the address, but not a Noctis server over
    /// https (another web page, a plain-http port, a router login).</summary>
    NotNoctis,
    /// <summary>First contact: the address's name does not resolve ("studio-pc.lan" typed wrong).</summary>
    UnknownHost,
    /// <summary>The desktop answers but is too old to sign phones in (no noctisSignIn).</summary>
    Outdated,
    /// <summary>Downloads are set to Wi-Fi only and the phone is on mobile data.</summary>
    WifiRequired,
    /// <summary>QR sign-in: the code is not (or no longer) valid — expired, already used, or
    /// replaced by a newer one. The server does not say which.</summary>
    PairingExpired,
    /// <summary>The remote: the computer has no player to control (the headless server), or this
    /// phone is signed in to an account other than its main one.</summary>
    RemoteNotAllowed,
}

public sealed class NoctisServerException(NoctisErrorKind kind, string message, Exception? inner = null)
    : Exception(message, inner)
{
    public NoctisErrorKind Kind { get; } = kind;
}

/// <summary>
/// The account service's certificate check (true = accept). <paramref name="platformTrusted"/>
/// is the platform's own verdict on the chain and the host name, as a browser would give it:
/// ignored for the computer's pinned certificate (self-signed, so it always "fails"), and the
/// only thing that counts at a public address (12-12, <see cref="NoctisServerClient"/>).
/// </summary>
public delegate bool NoctisCertificateCheck(X509Certificate2 certificate, bool platformTrusted);

/// <summary>
/// Builds the HTTP handler the account service talks through. The service passes a
/// certificate check; the platform wires it into its TLS stack and tells it what its own
/// verdict was. Windows and tests use a SocketsHttpHandler; Android an HttpClientHandler
/// (AndroidMessageHandler).
/// </summary>
public delegate HttpMessageHandler NoctisHandlerFactory(NoctisCertificateCheck acceptCertificate);

/// <summary>First contact with an address: the certificate it showed ("AB:CD:…", empty for
/// plain-http loopback) and whether the platform trusts it for that name (a certificate from a
/// public authority, as a reverse proxy has; never the computer's own).</summary>
public sealed record NoctisProbe(string Fingerprint, bool WebTrusted);

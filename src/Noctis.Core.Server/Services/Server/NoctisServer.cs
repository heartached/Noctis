using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Noctis.Models;

namespace Noctis.Services.Server;

/// <summary>
/// The built-in Noctis server: an OpenSubsonic-compatible REST API over Kestrel, so any
/// Subsonic client (and the coming Noctis Android app) can browse, stream and sync the
/// desktop library. Started only when the user switches it on in Settings.
///
/// Security model: HTTPS with the install's own certificate (clients pin its fingerprint from
/// the QR); accounts from <see cref="ServerUserStore"/> with hashed passwords; auth per request
/// by API key (<c>apiKey</c>) or username + password (<c>u</c>/<c>p</c>, plain or <c>enc:</c>hex)
/// over TLS. The legacy md5 token scheme (<c>t</c>/<c>s</c>) is refused with error 41 because it
/// needs a recoverable password on the server. Only the library's own files are ever served,
/// addressed by id — never by path.
/// </summary>
public sealed partial class NoctisServer : IAsyncDisposable
{
    private readonly IServerLibrary _library;
    private readonly ServerUserStore _users;
    private readonly string _serverVersion;
    private readonly LoginThrottle _throttle = new();
    private readonly PairingCodes _pairing = new();
    private WebApplication? _app;

    /// <summary>
    /// Most password checks (PBKDF2, 100k rounds: tens of ms of CPU each, for unknown names too)
    /// in flight at once. The login brake is per address and name, so a flood of made-up names
    /// is never throttled; without this cap it ran one PBKDF2 per thread and pegged the CPU.
    /// Keys (device, account) are looked up by hash and never wait here.
    /// </summary>
    public const int MaxConcurrentPasswordChecks = 2;

    /// <summary>How long a password check waits for a slot before the request is turned away (503).</summary>
    private static readonly TimeSpan PasswordQueueTimeout = TimeSpan.FromSeconds(10);

    private readonly SemaphoreSlim _passwordGate = new(MaxConcurrentPasswordChecks, MaxConcurrentPasswordChecks);

    /// <summary>Most password checks seen in flight at once (test seam for the cap).</summary>
    internal int PeakPasswordChecks => _peakPasswordChecks;
    private int _passwordChecks, _peakPasswordChecks;

    /// <param name="coverResizer">
    /// Makes a <c>getCoverArt&amp;size=N</c> copy: (album id, source path, longest side, ct) → path
    /// of a cached JPEG, or null when the cover cannot be shrunk safely. Null (the headless host)
    /// serves the original file whatever the size.
    /// </param>
    /// <param name="flacTranscoder">
    /// Serves <c>stream</c>/<c>download</c> with <c>format=flac</c> for an ALAC song: (track id,
    /// source path, ct) → path of a FLAC copy (see <see cref="FlacTranscodeCache.GetAsync"/>), or
    /// null when none can be made. Null (the headless host) or a null answer → the original file,
    /// exactly as without <c>format</c>.
    /// </param>
    public NoctisServer(IServerLibrary library, ServerUserStore users, string serverVersion, Sync.ILibrarySyncService? sync = null,
        Func<Guid, string, int, CancellationToken, Task<string?>>? coverResizer = null,
        Func<Guid, string, CancellationToken, Task<string?>>? flacTranscoder = null)
    {
        _library = library;
        _users = users;
        _serverVersion = serverVersion;
        _sync = sync;
        _coverResizer = coverResizer;
        _flacTranscoder = flacTranscoder;
    }

    /// <summary>Account &amp; Sync ledger; null or disabled → the sync endpoints answer error 50.</summary>
    private readonly Sync.ILibrarySyncService? _sync;

    private readonly Func<Guid, string, int, CancellationToken, Task<string?>>? _coverResizer;

    private readonly Func<Guid, string, CancellationToken, Task<string?>>? _flacTranscoder;

    /// <summary>The one <c>format</c> a client may ask stream/download for; any other value is ignored (original file).</summary>
    public const string FlacFormat = "flac";

    /// <summary>
    /// True when the library read the track as ALAC. TagLib names an MP4 sample entry
    /// "MPEG-4 Audio (alac)"; the extension fallback says "Apple Lossless (ALAC)". Unknown codec → false
    /// (the original is served).
    /// </summary>
    public static bool IsAlac(Track track) => track.Codec?.Contains("alac", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>Largest JSON push a device may send in one call (a seed of a big library is paged by the client).</summary>
    private const long MaxSyncPushBytes = 4L * 1024 * 1024;

    /// <summary>Most items one sync push may carry; a bigger push is refused whole so the client pages it.</summary>
    public const int MaxSyncPushItems = 2_000;

    /// <summary>Most ids one scrobble call may carry.</summary>
    public const int MaxScrobbleIds = 500;

    /// <summary>The only getCoverArt <c>size</c> values served; any other request snaps to the nearest (bounded cache).</summary>
    public static readonly int[] CoverSizes = { 64, 128, 256, 512, 1024 };

    /// <summary>Nearest of <see cref="CoverSizes"/> (ties go to the larger size).</summary>
    public static int SnapCoverSize(int requested)
        => CoverSizes.OrderBy(s => Math.Abs((long)s - requested)).ThenByDescending(s => s).First();

    // \z, not $: $ also matches before a trailing newline.
    private static readonly System.Text.RegularExpressions.Regex DeviceIdPattern = new(@"^[A-Za-z0-9_-]{8,64}\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    public bool IsRunning => _app is not null;

    /// <summary>The bound port (differs from the requested one when 0 was passed).</summary>
    public int Port { get; private set; }

    public bool IsHttps { get; private set; }

    /// <summary>Raised (from a worker thread) on every authenticated request; the UI shows "phone connected".</summary>
    public event EventHandler<string>? ClientAuthenticated;

    /// <summary>Raised (from a worker thread) when a device signs in or out, so the signed-in devices list can refresh.</summary>
    public event EventHandler? DevicesChanged;

    /// <summary>Test seam: the address used when a caller passes no <c>bindAddress</c> (the Settings
    /// phone card does not). The test assembly sets loopback so no test listens on all interfaces,
    /// which is what makes Windows Firewall prompt for the test runner.</summary>
    internal static IPAddress? DefaultBindAddressOverride { get; set; }

    /// <summary>Starts listening on all interfaces. <paramref name="certificate"/> null = plain HTTP (LAN testing only).
    /// <paramref name="bindAddress"/> narrows the listener (tests pass loopback so Windows Firewall never prompts).</summary>
    public async Task StartAsync(int port, X509Certificate2? certificate, CancellationToken ct = default, IPAddress? bindAddress = null)
    {
        if (_app is not null) return;

        // Production whatever the process environment says: in "Development" (a dev box's
        // ASPNETCORE_ENVIRONMENT) the host adds its developer exception page, which would hand
        // stack traces and source paths to whoever sends a request the pipeline chokes on.
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            ApplicationName = "Noctis",
            EnvironmentName = Microsoft.Extensions.Hosting.Environments.Production,
        });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.AddServerHeader = false;
            k.Limits.MaxRequestBodySize = 1024 * 1024; // form posts; noctisUploadTrack raises it for its own body
            k.Listen(bindAddress ?? DefaultBindAddressOverride ?? IPAddress.Any, port, listen =>
            {
                if (certificate is not null) listen.UseHttps(certificate);
            });
        });

        var app = builder.Build();
        Map(app);
        await app.StartAsync(ct).ConfigureAwait(false);

        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()?.Addresses.FirstOrDefault();
        Port = address is not null && Uri.TryCreate(address.Replace("[::]", "localhost").Replace("0.0.0.0", "localhost"), UriKind.Absolute, out var uri) ? uri.Port : port;
        IsHttps = certificate is not null;
        _app = app;
        DebugLogger.Info(DebugLogger.Category.State, "Server", $"listening on {(IsHttps ? "https" : "http")}://*:{Port}");
    }

    public async Task StopAsync()
    {
        // A QR code shown for this run dies with it, even if the server is never started again.
        _pairing.Revoke();
        if (_app is null) return;
        var app = _app;
        _app = null;
        try { await app.StopAsync().ConfigureAwait(false); }
        finally { await app.DisposeAsync().ConfigureAwait(false); }
        DebugLogger.Info(DebugLogger.Category.State, "Server", "stopped");
    }

    public ValueTask DisposeAsync() => new(StopAsync());

    // ── Routing ─────────────────────────────────────────────────────────────

    private static readonly HashSet<string> NoAuthMethods = new(StringComparer.OrdinalIgnoreCase) { "ping", "getOpenSubsonicExtensions" };

    /// <summary>
    /// Refuse (HTTP 403, before any auth) clients whose address is not on a private network
    /// (<see cref="ClientAddressPolicy.IsPrivate"/>). The desktop app turns this on — its server
    /// is for the home network; the headless host leaves it off (it is meant to sit behind a
    /// reverse proxy / port forward). Set before <see cref="StartAsync"/>.
    /// </summary>
    public bool PrivateClientsOnly { get; set; }

    /// <summary>Whether a local address of this PC is on a VPN tunnel adapter (Tailscale and the
    /// like): a 100.64 client is a home client only over one (<see cref="ClientAddressPolicy.IsHomeClient"/>).
    /// Tests pass their own.</summary>
    internal Func<IPAddress, bool> IsTunnelAddress { get; set; } = VpnInterfaces.IsTunnelAddress;

    /// <summary>
    /// Phone sign-in: <c>noctisSignIn</c> / <c>noctisSignOut</c> and the per-device keys they issue.
    /// The desktop turns it off while its account features are parked: the two methods answer
    /// "Unknown method" and a device key left by an earlier build is refused like an unknown key.
    /// The headless host leaves it on. Set before <see cref="StartAsync"/>.
    /// </summary>
    public bool DeviceSignInEnabled { get; set; } = true;

    private static bool IsDeviceSignInMethod(string method)
        => method.Equals("noctisSignIn", StringComparison.OrdinalIgnoreCase) || method.Equals("noctisSignOut", StringComparison.OrdinalIgnoreCase)
           || method.Equals(PairSignInMethod, StringComparison.OrdinalIgnoreCase);

    // ── QR sign-in (see PairingCodes for the threat model) ──

    /// <summary>Trades the one-time code from the desktop's QR for a device key (form POST:
    /// <c>code</c>, <c>deviceId</c>, <c>deviceName</c>; no other credential).</summary>
    public const string PairSignInMethod = "noctisPairSignIn";

    /// <summary>The login brake's bucket for QR codes: one per address. No account name can hold
    /// a control character, so it never shares a bucket with a password login.</summary>
    internal const string PairingThrottleName = "\u0001pairing";

    /// <summary>Raised (from a worker thread) when a phone signed in with the QR code, which is
    /// then used up: the desktop shows a new one.</summary>
    public event EventHandler? PairingCodeUsed;

    /// <summary>
    /// A new one-time code for <paramref name="user"/>'s QR, valid for <see cref="PairingCodes.Lifetime"/>;
    /// any code issued before stops working. Only while running with phone sign-in on.
    /// </summary>
    public string IssuePairingCode(string user, out DateTime expiresUtc)
    {
        if (_app is null || !DeviceSignInEnabled) throw new InvalidOperationException("The server is not signing phones in.");
        return _pairing.Issue(user, out expiresUtc);
    }

    /// <summary>Kills the live QR code (the panel showing it closed).</summary>
    public void RevokePairingCode() => _pairing.Revoke();

    /// <summary>Tests: whether a QR code is live.</summary>
    internal bool HasLivePairingCode => _pairing.IsLive;

    /// <summary>Request header that carries an API key, so stream/cover URLs never contain one. Wins over <c>apiKey=</c>.</summary>
    public const string KeyHeader = "X-Noctis-Key";

    private void Map(WebApplication app)
    {
        app.Use(async (ctx, next) =>
        {
            if (PrivateClientsOnly && !ClientAddressPolicy.IsHomeClient(ctx.Connection.RemoteIpAddress, ctx.Connection.LocalIpAddress, IsTunnelAddress))
            {
                ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            await next(ctx).ConfigureAwait(false);
        });
        // Subsonic: /rest/<method>[.view], GET or form POST, params in query or form.
        app.Map("/rest/{method}", HandleAsync);
        app.MapGet("/", () => Results.Text("Noctis server is running. Point a Subsonic client at this address.", "text/plain"));
    }

    /// <summary>The request's API key: the <see cref="KeyHeader"/> header, else <c>apiKey=</c>; null when neither.</summary>
    private static string? ApiKeyOf(HttpContext ctx, Params p)
        => ctx.Request.Headers[KeyHeader].FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)) ?? p.Get("apiKey");

    private async Task HandleAsync(HttpContext ctx, string method)
    {
        if (method.EndsWith(".view", StringComparison.OrdinalIgnoreCase)) method = method[..^5];
        // The sign-in reply carries a new key: no cache (or proxy) may keep it.
        if (method.Equals("noctisSignIn", StringComparison.OrdinalIgnoreCase) || method.Equals(PairSignInMethod, StringComparison.OrdinalIgnoreCase))
            ctx.Response.Headers.CacheControl = "no-store";
        string? format = null;
        try
        {
            // Inside the try: a form the reader refuses (too many values) is an error reply
            // like any other, never an unhandled exception for the host to render.
            var p = await ReadParamsAsync(ctx).ConfigureAwait(false);
            format = p.Get("f");
            // Parked sign-in: refused before auth, so no password is checked for it.
            if (!DeviceSignInEnabled && IsDeviceSignInMethod(method))
            {
                await WriteAsync(ctx, SubsonicResponse.Error(SubsonicResponse.ErrGeneric, $"Unknown method '{method}'", format, _serverVersion), 200).ConfigureAwait(false);
                return;
            }

            // The QR code is its own credential: handled whole here, before password/key auth.
            if (method.Equals(PairSignInMethod, StringComparison.OrdinalIgnoreCase))
            {
                await PairSignInAsync(ctx, p, format).ConfigureAwait(false);
                return;
            }

            if (!NoAuthMethods.Contains(method))
            {
                var apiKey = ApiKeyOf(ctx, p);
                // noctisSignIn trades the account password for a device key; a key cannot stand in for it.
                if (method.Equals("noctisSignIn", StringComparison.OrdinalIgnoreCase) && apiKey is not null)
                {
                    await WriteAsync(ctx, SubsonicResponse.Error(SubsonicResponse.ErrAuthMechanismNotSupported,
                        "Sign in with the account name and password.", format, _serverVersion), 200).ConfigureAwait(false);
                    return;
                }

                // A password check waits for one of the few slots (MaxConcurrentPasswordChecks)
                // before anything else, so a refusal below holds no brake reservation. A flood
                // that keeps the slots busy this long is turned away, not queued without end.
                var checkingPassword = apiKey is null;
                if (checkingPassword && !await _passwordGate.WaitAsync(PasswordQueueTimeout, ctx.RequestAborted).ConfigureAwait(false))
                {
                    ctx.Response.Headers.RetryAfter = "5";
                    await WriteAsync(ctx, SubsonicResponse.Error(SubsonicResponse.ErrGeneric,
                        "The server is busy checking passwords. Try again in a moment.", format, _serverVersion), 503).ConfigureAwait(false);
                    return;
                }
                try
                {
                    if (checkingPassword)
                    {
                        var inFlight = Interlocked.Increment(ref _passwordChecks);
                        for (var peak = _peakPasswordChecks; inFlight > peak; peak = _peakPasswordChecks)
                            if (Interlocked.CompareExchange(ref _peakPasswordChecks, inFlight, peak) == peak) break;
                    }

                    // Brute-force brake per remote address + account name: after repeated bad
                    // logins for a name, that name is refused for a while, before its password is
                    // even checked. Keyed by name too because behind the documented reverse proxy
                    // every client shares the proxy's address, and one bad client must not lock out
                    // every account. API keys are 256-bit random (not guessable), so a request that
                    // carries one is never throttled. The attempt is reserved (counted) BEFORE the
                    // password is verified, so parallel requests cannot each get a free guess.
                    // Keyed by the account the name means (ResolveSignInName), so the profile
                    // name is not a second set of guesses at the main account.
                    var client = ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";
                    var canCheckPassword = checkingPassword && p.Get("p") is not null && p.Get("t") is null;
                    var name = canCheckPassword ? p.Get("u") : null;
                    var signInName = name is null ? null : ResolveSignInName(name);
                    var throttleKey = signInName is null ? null : LoginThrottle.Key(client, signInName);
                    var lockedNow = false;
                    if (throttleKey is not null && !_throttle.TryReserve(throttleKey, out var retryAfter, out lockedNow))
                    {
                        ctx.Response.Headers.RetryAfter = ((int)Math.Ceiling(retryAfter.TotalSeconds)).ToString();
                        await WriteAsync(ctx, SubsonicResponse.Error(SubsonicResponse.ErrWrongCredentials,
                            "Too many failed login attempts. Try again later.", format, _serverVersion), 429).ConfigureAwait(false);
                        return;
                    }

                    var (user, device, error, errorMessage) = Authenticate(p, apiKey, signInName);
                    if (user is null)
                    {
                        if (lockedNow) DebugLogger.Warn(DebugLogger.Category.State, "Server", $"login lockout for {client}");
                        await WriteAsync(ctx, SubsonicResponse.Error(error, errorMessage, format, _serverVersion), 200).ConfigureAwait(false);
                        return;
                    }
                    if (throttleKey is not null) _throttle.RecordSuccess(throttleKey);
                    ClientAuthenticated?.Invoke(this, user.Name);
                    ctx.Items["user"] = user;
                    if (device is not null) ctx.Items["device"] = device;
                }
                finally
                {
                    if (checkingPassword)
                    {
                        Interlocked.Decrement(ref _passwordChecks);
                        _passwordGate.Release();
                    }
                }
            }

            // A guest browses and plays; everything else is refused here, before any handler runs.
            if (ctx.Items["user"] is ServerUser { IsGuest: true } guest)
            {
                var verdict = GuestMay(method, guest);
                if (verdict == GuestVerdict.Refused)
                {
                    await WriteAsync(ctx, SubsonicResponse.Error(SubsonicResponse.ErrNotAuthorized,
                        "A guest account can browse and play this library, nothing else.", format, _serverVersion), 200).ConfigureAwait(false);
                    return;
                }
                if (verdict == GuestVerdict.Ignored)
                {
                    await WriteAsync(ctx, SubsonicResponse.Ok(new JsonObject(), format, _serverVersion), 200).ConfigureAwait(false);
                    return;
                }
            }

            if (await TryHandleBinaryAsync(ctx, method, p).ConfigureAwait(false)) return;

            var payload = await DispatchAsync(method, p, ctx).ConfigureAwait(false);
            if (payload is null)
            {
                await WriteAsync(ctx, SubsonicResponse.Error(SubsonicResponse.ErrGeneric, $"Unknown method '{method}'", format, _serverVersion), 200).ConfigureAwait(false);
                return;
            }
            await WriteAsync(ctx, SubsonicResponse.Ok(payload, format, _serverVersion), 200).ConfigureAwait(false);
        }
        catch (SubsonicException ex)
        {
            await WriteAsync(ctx, SubsonicResponse.Error(ex.Code, ex.Message, format, _serverVersion), 200).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested)
        {
            // The client hung up (while waiting for a password slot, say): nobody to answer.
        }
        catch (BadHttpRequestException ex)
        {
            // Kestrel's own verdict (a body over the limit is 413): its status, our envelope.
            await WriteAsync(ctx, SubsonicResponse.Error(SubsonicResponse.ErrGeneric, "Bad request", format, _serverVersion), ex.StatusCode).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            DebugLogger.Error(DebugLogger.Category.Error, "Server", $"{method}: {ex.Message}");
            await WriteAsync(ctx, SubsonicResponse.Error(SubsonicResponse.ErrGeneric, "Server error", format, _serverVersion), 200).ConfigureAwait(false);
        }
    }

    private sealed class SubsonicException : Exception
    {
        public int Code { get; }
        public SubsonicException(int code, string message) : base(message) => Code = code;
    }

    private static SubsonicException Missing(string name) => new(SubsonicResponse.ErrMissingParameter, $"Required parameter '{name}' is missing");
    private static SubsonicException NotFound() => new(SubsonicResponse.ErrNotFound, "The requested data was not found");

    // ── Device sign-in (password or QR code) ────────────────────────────────

    /// <summary>The phone's id and name from a sign-in, validated (error 10 otherwise).</summary>
    private static (string DeviceId, string DeviceName) DeviceFields(Params p)
    {
        var deviceId = p.Get("deviceId") ?? throw Missing("deviceId");
        if (!DeviceIdPattern.IsMatch(deviceId))
            throw new SubsonicException(SubsonicResponse.ErrMissingParameter, "Parameter 'deviceId' must be 8–64 letters, digits, '-' or '_'");
        var deviceName = CleanDeviceName(p.Get("deviceName"))
            ?? throw new SubsonicException(SubsonicResponse.ErrMissingParameter, "Parameter 'deviceName' must be 1–64 characters");
        return (deviceId, deviceName);
    }

    /// <summary>Issues the device's key and the reply both sign-ins give (<c>noctisSignIn</c>):
    /// one path, so the device list, Remove and sign-out treat a QR phone like any other.</summary>
    private JsonObject SignInReply(ServerUser user, string deviceId, string deviceName)
    {
        var key = _users.IssueDeviceKey(user.Name, deviceId, deviceName);
        DebugLogger.Info(DebugLogger.Category.State, "Server", $"device signed in: {deviceName}");
        DevicesChanged?.Invoke(this, EventArgs.Empty);
        var signIn = new JsonObject
        {
            ["apiKey"] = key,
            ["user"] = user.Name,
            ["server"] = _sync?.DeviceName ?? Environment.MachineName,
            ["syncEnabled"] = _sync is { IsEnabled: true },
        };
        if (DisplayName() is { } displayName) signIn["displayName"] = displayName;
        return new JsonObject { ["noctisSignIn"] = signIn };
    }

    /// <summary>
    /// noctisPairSignIn: the QR code's secret for a device key. The code must come in the form
    /// body (never the URL, which proxies and logs keep) and alone: a key, a user or a password
    /// with it is refused. Every attempt goes through the login brake for the caller's address,
    /// reserved before the code is checked, as a password is. A wrong, used or expired code all
    /// answer the same error 40, so nothing tells a guesser which.
    /// </summary>
    private async Task PairSignInAsync(HttpContext ctx, Params p, string? format)
    {
        if (ApiKeyOf(ctx, p) is not null || p.Get("u") is not null || p.Get("p") is not null || p.Get("t") is not null)
        {
            await WriteAsync(ctx, SubsonicResponse.Error(SubsonicResponse.ErrAuthMechanismNotSupported,
                "Sign in with the QR code alone.", format, _serverVersion), 200).ConfigureAwait(false);
            return;
        }
        if (ctx.Request.Query.ContainsKey("code") || !ctx.Request.HasFormContentType)
        {
            await WriteAsync(ctx, SubsonicResponse.Error(SubsonicResponse.ErrMissingParameter,
                "Send the code in a form POST.", format, _serverVersion), 200).ConfigureAwait(false);
            return;
        }
        // Checked before the code, so a malformed request never uses it up.
        var (deviceId, deviceName) = DeviceFields(p);

        var client = ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var throttleKey = LoginThrottle.Key(client, PairingThrottleName);
        if (!_throttle.TryReserve(throttleKey, out var retryAfter, out var lockedNow))
        {
            ctx.Response.Headers.RetryAfter = ((int)Math.Ceiling(retryAfter.TotalSeconds)).ToString();
            await WriteAsync(ctx, SubsonicResponse.Error(SubsonicResponse.ErrWrongCredentials,
                "Too many failed sign-ins. Try again later.", format, _serverVersion), 429).ConfigureAwait(false);
            return;
        }

        var user = _pairing.TryRedeem(p.Get("code"), out var userName)
            ? _users.List().FirstOrDefault(u => string.Equals(u.Name, userName, StringComparison.OrdinalIgnoreCase))
            : null;
        if (user is null)
        {
            // Never the code itself in the log, only that a pairing failed.
            if (lockedNow) DebugLogger.Warn(DebugLogger.Category.State, "Server", $"QR sign-in lockout for {client}");
            await WriteAsync(ctx, SubsonicResponse.Error(SubsonicResponse.ErrWrongCredentials,
                "This sign-in code is not valid. Show a new one on the computer.", format, _serverVersion), 200).ConfigureAwait(false);
            return;
        }
        _throttle.RecordSuccess(throttleKey);
        ClientAuthenticated?.Invoke(this, user.Name);
        var reply = SignInReply(user, deviceId, deviceName);
        PairingCodeUsed?.Invoke(this, EventArgs.Empty);
        await WriteAsync(ctx, SubsonicResponse.Ok(reply, format, _serverVersion), 200).ConfigureAwait(false);
    }

    // ── Auth ────────────────────────────────────────────────────────────────

    /// <summary>
    /// The account a sign-in name means: an account's own name (its email, any case), or the
    /// desktop's profile name ("Username" in Settings), which stands for the main account (the
    /// admin, else the first). Anything else is passed on unchanged and fails in Verify, which
    /// takes the same time either way.
    /// </summary>
    internal string ResolveSignInName(string name)
    {
        var typed = name.Trim();
        var users = _users.List();
        // The stored spelling, so the phone keeps the account's own name whatever case was typed.
        if (users.FirstOrDefault(x => string.Equals(x.Name, typed, StringComparison.OrdinalIgnoreCase)) is { } match) return match.Name;
        var profile = _library.ProfileName?.Trim();
        if (string.IsNullOrEmpty(profile) || !string.Equals(profile, typed, StringComparison.OrdinalIgnoreCase)) return typed;
        return MainAccount(users)?.Name ?? typed;
    }

    /// <summary>The desktop's profile name for the phone's account header, or null when it has none.
    /// The desktop keeps one profile, so every account on it shows the owner's name (as the picture).</summary>
    private string? DisplayName() => _library.ProfileName?.Trim() is { Length: > 0 } name ? name : null;

    /// <summary>
    /// How long a song file's "is it on disk" answer is reused. The library can list songs whose
    /// file was deleted or moved outside Noctis; the server leaves those out of what it lists (a
    /// phone offered them could neither stream nor download them: download answered 70 for each).
    /// A File.Exists costs ~50–160 µs on a warm Windows disk (measured 10-11: 7000 files in
    /// 340 ms–1.1 s), and a phone's catalog read is ~16 requests, so the answers are kept for a
    /// minute instead of re-asked per request: one pass per catalog read.
    /// </summary>
    internal TimeSpan FileCheckMaxAge { get; set; } = TimeSpan.FromMinutes(1);

    private readonly object _fileCheckGate = new();
    private readonly Dictionary<string, bool> _fileExists = new(StringComparer.Ordinal);
    private DateTime _fileChecksAtUtc;

    /// <summary>
    /// The snapshot without songs whose file is gone, and without albums left with none. Keyed by
    /// path, so a new or relinked song is checked when first seen. A whole library missing (an
    /// unplugged drive) lists nothing; the phone keeps what it has when a catalog comes back empty.
    /// </summary>
    internal LibrarySnapshot Playable(LibrarySnapshot snap)
    {
        var tracks = new List<Track>(snap.Tracks.Count);
        lock (_fileCheckGate)
        {
            var now = DateTime.UtcNow;
            if (now - _fileChecksAtUtc >= FileCheckMaxAge)
            {
                _fileExists.Clear();
                _fileChecksAtUtc = now;
            }
            foreach (var t in snap.Tracks)
            {
                var path = t.FilePath ?? string.Empty;
                if (!_fileExists.TryGetValue(path, out var exists))
                    _fileExists[path] = exists = path.Length > 0 && File.Exists(path);
                if (exists) tracks.Add(t);
            }
        }
        if (tracks.Count == snap.Tracks.Count) return snap;
        var listed = tracks.Select(t => t.AlbumId).ToHashSet();
        var hadSongs = snap.Tracks.Select(t => t.AlbumId).ToHashSet();
        var albums = snap.Albums.Where(a => listed.Contains(a.Id) || !hadSongs.Contains(a.Id)).ToList();
        return snap with { Tracks = tracks, Albums = albums };
    }

    /// <summary>The requesting user; <c>Device</c> is set when the API key is a signed-in device's key.
    /// <paramref name="signInName"/> is <c>u</c> as <see cref="ResolveSignInName"/> read it (the caller
    /// keyed the login brake by it); null when there is no <c>u</c>.</summary>
    private (ServerUser? User, ServerDevice? Device, int Error, string Message) Authenticate(Params p, string? apiKey, string? signInName)
    {
        var u = p.Get("u");
        var pw = p.Get("p");
        var t = p.Get("t");

        if (apiKey is not null)
        {
            if (u is not null || pw is not null || t is not null)
                return (null, null, 43, "Multiple conflicting authentication mechanisms provided");
            // Account keys and device keys alike; a revoked or unknown key is 40 (the phone then signs out).
            var byKey = _users.ByApiKey(apiKey, out var device);
            if (device is not null && !DeviceSignInEnabled) byKey = null; // parked sign-in (see DeviceSignInEnabled)
            return byKey is null ? (null, null, SubsonicResponse.ErrWrongCredentials, "Invalid API key") : (byKey, device, 0, "");
        }
        if (u is null) return (null, null, SubsonicResponse.ErrMissingParameter, "Required parameter 'u' is missing");
        if (t is not null || pw is null)
            return (null, null, SubsonicResponse.ErrTokenAuthNotSupported, "Token authentication not supported. Use an API key, or a password over HTTPS.");

        if (pw.StartsWith("enc:", StringComparison.OrdinalIgnoreCase))
        {
            try { pw = System.Text.Encoding.UTF8.GetString(Convert.FromHexString(pw[4..])); }
            catch (FormatException) { return (null, null, SubsonicResponse.ErrWrongCredentials, "Wrong username or password"); }
        }
        var user = _users.Verify(signInName ?? ResolveSignInName(u), pw);
        return user is null ? (null, null, SubsonicResponse.ErrWrongCredentials, "Wrong username or password") : (user, null, 0, "");
    }

    // ── Binary endpoints: stream / download / getCoverArt / getNoctisPlaylistCover / getNoctisAnimatedCover / getAvatar

    private async Task<bool> TryHandleBinaryAsync(HttpContext ctx, string method, Params p)
    {
        switch (method.ToLowerInvariant())
        {
            case "stream":
            case "download":
            {
                var id = p.Get("id") ?? throw Missing("id");
                var snap = await _library.SnapshotAsync().ConfigureAwait(false);
                var track = Ids.Track(snap, id) ?? throw NotFound();
                if (!File.Exists(track.FilePath)) throw NotFound();
                var path = track.FilePath;
                var contentType = ContentTypeFor(path);
                // fileDownloadName writes an RFC 5987 filename* (UTF-8) with an ASCII fallback;
                // a raw non-ASCII name in the header makes Kestrel throw.
                var downloadName = method.Equals("download", StringComparison.OrdinalIgnoreCase) ? Path.GetFileName(path) : null;
                // format=flac on an ALAC song: a lossless FLAC copy for phones without an ALAC
                // decoder. The copy is named from the library's Guid only; the request picks
                // nothing but the allow-listed format. No copy → the original, as today.
                if (_flacTranscoder is not null && IsAlac(track)
                    && string.Equals(p.Get("format"), FlacFormat, StringComparison.OrdinalIgnoreCase))
                {
                    string? flac = null;
                    try { flac = await _flacTranscoder(track.Id, path, ctx.RequestAborted).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested) { return true; }
                    catch (Exception ex)
                    {
                        DebugLogger.Warn(DebugLogger.Category.State, "Server", $"flac transcode failed: {ex.GetType().Name}");
                    }
                    if (flac is not null && File.Exists(flac))
                    {
                        path = flac;
                        contentType = "audio/flac";
                        if (downloadName is not null) downloadName = Path.ChangeExtension(downloadName, ".flac");
                    }
                }
                ctx.Response.Headers.CacheControl = "private, max-age=0";
                await Results.File(path, contentType, downloadName, enableRangeProcessing: true).ExecuteAsync(ctx).ConfigureAwait(false);
                return true;
            }
            case "getcoverart":
            {
                var id = p.Get("id") ?? throw Missing("id");
                var snap = await _library.SnapshotAsync().ConfigureAwait(false);
                var albumId = Ids.CoverAlbumId(snap, id) ?? throw NotFound();
                var path = _library.ArtworkPath(albumId) ?? throw NotFound();
                // size=N: a JPEG whose longest side is N (snapped to CoverSizes, never upscaled).
                // A cover the resizer refuses (too big to decode safely, or not an image) is 70,
                // not the original: a client asking for a small cover must never receive a
                // decode bomb. No size (or no resizer: headless host) → the original file.
                if (_coverResizer is not null && int.TryParse(p.Get("size"), out var size))
                {
                    string? resized = null;
                    try { resized = await _coverResizer(albumId, path, SnapCoverSize(size), ctx.RequestAborted).ConfigureAwait(false); }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        DebugLogger.Warn(DebugLogger.Category.State, "Server", $"cover resize failed: {ex.Message}");
                    }
                    if (resized is null || !File.Exists(resized)) throw NotFound();
                    ctx.Response.Headers.CacheControl = "private, max-age=86400";
                    await Results.File(resized, "image/jpeg").ExecuteAsync(ctx).ConfigureAwait(false);
                    return true;
                }
                ctx.Response.Headers.CacheControl = "private, max-age=86400";
                await Results.File(path, ContentTypeFor(path)).ExecuteAsync(ctx).ConfigureAwait(false);
                return true;
            }
            case "getnoctisplaylistcover":
                await ServePlaylistCoverAsync(ctx, p).ConfigureAwait(false);
                return true;
            case "getnoctisanimatedcover":
                await ServeAnimatedCoverAsync(ctx, p).ConfigureAwait(false);
                return true;
            case "getavatar":
            {
                // The caller's own picture only: another account's name is 70, never the owner's
                // picture handed to whoever asks. No username = the caller (Subsonic requires it;
                // the phone sends it, a lenient default costs nothing).
                var user = (ServerUser)ctx.Items["user"]!;
                var name = p.Get("username");
                if (name is not null && !name.Equals(user.Name, StringComparison.OrdinalIgnoreCase)) throw NotFound();
                var path = _library.AvatarPath(user.Name) ?? throw NotFound();
                // The setting can name any file on the PC: serve it only as a picture.
                var contentType = ContentTypeFor(path);
                if (!contentType.StartsWith("image/", StringComparison.Ordinal)) throw NotFound();
                // A changed picture keeps no name the phone could cache by: always revalidate.
                ctx.Response.Headers.CacheControl = "private, no-cache";
                await Results.File(path, contentType).ExecuteAsync(ctx).ConfigureAwait(false);
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// noctisCover on a search3 album (a Noctis extension; other clients ignore it): its cover file's
    /// version, the last write in hex ticks (the stamp the resized copies are named by). The phone
    /// compares it with the version it holds and downloads only a cover changed here. No cover, no field.
    /// </summary>
    private JsonObject WithCoverVersion(JsonObject album, Guid albumId)
    {
        try
        {
            if (_library.ArtworkPath(albumId) is { } path)
                album["noctisCover"] = File.GetLastWriteTimeUtc(path).Ticks.ToString("x", System.Globalization.CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* no version: the phone keeps its 30-day rule */ }
        return album;
    }

    internal static string ContentTypeFor(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".mp3" => "audio/mpeg", ".flac" => "audio/flac", ".m4a" or ".m4b" or ".mp4" or ".alac" => "audio/mp4", ".aac" => "audio/aac",
        ".ogg" or ".oga" => "audio/ogg", ".opus" => "audio/ogg", ".wav" => "audio/wav", ".wma" => "audio/x-ms-wma",
        ".aif" or ".aiff" => "audio/aiff", ".ape" => "audio/x-ape", ".wv" => "audio/x-wavpack", ".dsf" => "audio/x-dsf",
        ".jpg" or ".jpeg" => "image/jpeg", ".png" => "image/png", ".webp" => "image/webp", ".gif" => "image/gif",
        ".bmp" => "image/bmp", // the desktop's profile picture picker offers .bmp
        _ => "application/octet-stream",
    };

    // ── JSON endpoints ──────────────────────────────────────────────────────

    private async Task<JsonObject?> DispatchAsync(string method, Params p, HttpContext ctx)
    {
        switch (method.ToLowerInvariant())
        {
            case "ping": return new JsonObject();
            case "getlicense": return new JsonObject { ["license"] = new JsonObject { ["valid"] = true } };
            case "getopensubsonicextensions":
                return new JsonObject
                {
                    ["openSubsonicExtensions"] = new JsonArray(
                        new JsonObject { ["name"] = "apiKeyAuthentication", ["versions"] = new JsonArray(1) },
                        new JsonObject { ["name"] = "formPost", ["versions"] = new JsonArray(1) }),
                };
            case "getmusicfolders":
                return new JsonObject { ["musicFolders"] = new JsonObject { ["musicFolder"] = new JsonArray(new JsonObject { ["id"] = 1, ["name"] = "Library" }) } };
            case "getuser":
            {
                var user = (ServerUser)ctx.Items["user"]!;
                return new JsonObject { ["user"] = UserObject(user) };
            }

            // ── Noctis extension: device sign-in (the phone trades the password for its own key once) ──
            case "noctissignin":
            {
                // Reached only with a verified password (a key was refused before auth, error 42).
                var user = (ServerUser)ctx.Items["user"]!;
                var (deviceId, deviceName) = DeviceFields(p);
                return SignInReply(user, deviceId, deviceName);
            }
            // Songs sent from the phone (NoctisServer.Upload.cs): body streamed to disk, not to a snapshot.
            case "noctisuploadtrack":
                return await UploadTrackAsync(p, ctx).ConfigureAwait(false);
            case "noctisuploadplaylistcover":
                return await UploadPlaylistCoverAsync(ctx).ConfigureAwait(false);
            case "noctishastracks":
                return await HasTracksAsync(p, ctx).ConfigureAwait(false);
            case "noctissignout":
            {
                if (ctx.Items["device"] is not ServerDevice device)
                    throw new SubsonicException(SubsonicResponse.ErrAuthMechanismNotSupported, "Sign out with the key this device signed in with.");
                _users.RevokeDevice(device.User, device.DeviceId);
                DevicesChanged?.Invoke(this, EventArgs.Empty);
                return new JsonObject();
            }
            // ── Noctis extension: the phone's remote for this computer's player (NoctisServer.Remote.cs) ──
            case "getnoctisremote":
                return await RemoteStateAsync(p, ctx).ConfigureAwait(false);
            case "noctisremotecontrol":
                return await RemoteControlAsync(p, ctx).ConfigureAwait(false);
        }

        var snap = Playable(await _library.SnapshotAsync().ConfigureAwait(false));
        var view = new LibraryView(snap);

        switch (method.ToLowerInvariant())
        {
            case "getartists":
            case "getindexes":
            {
                var index = view.ArtistIndex();
                var key = method.Equals("getindexes", StringComparison.OrdinalIgnoreCase) ? "indexes" : "artists";
                return new JsonObject { [key] = new JsonObject { ["ignoredArticles"] = "The El La Los Las Le Les", ["index"] = index } };
            }
            case "getartist":
            {
                var artist = view.Artist(p.Get("id") ?? throw Missing("id")) ?? throw NotFound();
                var obj = view.ArtistObject(artist);
                obj["album"] = new JsonArray(view.AlbumsOf(artist).Select(view.AlbumObject).ToArray());
                return new JsonObject { ["artist"] = obj };
            }
            case "getmusicdirectory":
            {
                var id = p.Get("id") ?? throw Missing("id");
                if (view.Artist(id) is { } artist)
                {
                    var children = view.AlbumsOf(artist).Select(a => { var o = view.AlbumObject(a); o["isDir"] = true; o["parent"] = Ids.ArtistId(artist); o["title"] = a.Name; return o; });
                    return new JsonObject { ["directory"] = new JsonObject { ["id"] = id, ["name"] = artist.Name, ["child"] = new JsonArray(children.ToArray()) } };
                }
                if (view.Album(id) is { } album)
                    return new JsonObject { ["directory"] = new JsonObject { ["id"] = id, ["parent"] = view.ArtistIdOf(album), ["name"] = album.Name, ["child"] = new JsonArray(view.SongsOf(album).Select(view.SongObject).ToArray()) } };
                throw NotFound();
            }
            case "getalbum":
            {
                var album = view.Album(p.Get("id") ?? throw Missing("id")) ?? throw NotFound();
                var obj = view.AlbumObject(album);
                obj["song"] = new JsonArray(view.SongsOf(album).Select(view.SongObject).ToArray());
                return new JsonObject { ["album"] = obj };
            }
            case "getsong":
            {
                var track = Ids.Track(snap, p.Get("id") ?? throw Missing("id")) ?? throw NotFound();
                return new JsonObject { ["song"] = view.SongObject(track) };
            }
            case "getalbumlist":
            case "getalbumlist2":
            {
                var type = p.Get("type") ?? throw Missing("type");
                var size = Math.Clamp(p.Int("size", 10), 1, 500);
                var offset = Math.Max(0, p.Int("offset", 0));
                var albums = view.AlbumList(type, p.Get("genre"), p.Int("fromYear", 0), p.Int("toYear", 0)).Skip(offset).Take(size);
                var key = method.Equals("getalbumlist", StringComparison.OrdinalIgnoreCase) ? "albumList" : "albumList2";
                return new JsonObject { [key] = new JsonObject { ["album"] = new JsonArray(albums.Select(view.AlbumObject).ToArray()) } };
            }
            case "getrandomsongs":
            {
                var size = Math.Clamp(p.Int("size", 10), 1, 500);
                var songs = snap.Tracks.OrderBy(_ => Random.Shared.Next()).Take(size);
                return new JsonObject { ["randomSongs"] = new JsonObject { ["song"] = new JsonArray(songs.Select(view.SongObject).ToArray()) } };
            }
            case "getgenres":
            {
                // One entry per single genre: a "Rock; Pop" song counts under Rock and Pop, not
                // as a third "Rock; Pop" genre (GitHub #136; the desktop splits the same way).
                var genres = snap.Tracks.SelectMany(t => Track.SplitGenres(t.Genre), (t, g) => (Track: t, Genre: g))
                    .GroupBy(x => x.Genre, StringComparer.OrdinalIgnoreCase)
                    .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
                    .Select(g => new JsonObject { ["value"] = g.Key, ["songCount"] = g.Count(), ["albumCount"] = g.Select(x => x.Track.AlbumId).Distinct().Count() });
                return new JsonObject { ["genres"] = new JsonObject { ["genre"] = new JsonArray(genres.ToArray()) } };
            }
            case "getsongsbygenre":
            {
                var genre = p.Get("genre") ?? throw Missing("genre");
                var songs = snap.Tracks.Where(t => LibraryView.HasGenre(t.Genre, genre))
                    .Skip(Math.Max(0, p.Int("offset", 0))).Take(Math.Clamp(p.Int("count", 10), 1, 500));
                return new JsonObject { ["songsByGenre"] = new JsonObject { ["song"] = new JsonArray(songs.Select(view.SongObject).ToArray()) } };
            }
            case "search2":
            case "search3":
            {
                var query = (p.Get("query") ?? "").Trim().Trim('"');
                var artists = view.SearchArtists(query).Skip(p.Int("artistOffset", 0)).Take(Math.Clamp(p.Int("artistCount", 20), 0, 500));
                var albums = view.SearchAlbums(query).Skip(p.Int("albumOffset", 0)).Take(Math.Clamp(p.Int("albumCount", 20), 0, 500));
                var songs = view.SearchSongs(query).Skip(p.Int("songOffset", 0)).Take(Math.Clamp(p.Int("songCount", 20), 0, 500));
                var key = method.Equals("search2", StringComparison.OrdinalIgnoreCase) ? "searchResult2" : "searchResult3";
                return new JsonObject
                {
                    [key] = new JsonObject
                    {
                        ["artist"] = new JsonArray(artists.Select(view.ArtistObject).ToArray()),
                        ["album"] = new JsonArray(albums.Select(a => WithCoverVersion(view.AlbumObject(a), a.Id)).ToArray()),
                        ["song"] = new JsonArray(songs.Select(view.SongObject).ToArray()),
                    },
                };
            }
            case "getstarred":
            case "getstarred2":
            {
                var key = method.Equals("getstarred", StringComparison.OrdinalIgnoreCase) ? "starred" : "starred2";
                // The favourites are the owner's: a guest has none here and is not shown theirs.
                var ownFavorites = ctx.Items["user"] is not ServerUser { IsGuest: true };
                var starredTracks = snap.Tracks.Where(t => ownFavorites && t.IsFavorite).ToList();
                var starredAlbums = snap.Albums.Where(a => ownFavorites && a.Tracks.Count > 0 && a.Tracks.All(t => t.IsFavorite)).ToList();
                var starredArtists = snap.Artists.Where(a => ownFavorites && a.IsFavorite).ToList();
                return new JsonObject
                {
                    [key] = new JsonObject
                    {
                        ["artist"] = new JsonArray(starredArtists.Select(view.ArtistObject).ToArray()),
                        ["album"] = new JsonArray(starredAlbums.Select(view.AlbumObject).ToArray()),
                        ["song"] = new JsonArray(starredTracks.Select(view.SongObject).ToArray()),
                    },
                };
            }
            case "star":
            case "unstar":
            {
                var starred = method.Equals("star", StringComparison.OrdinalIgnoreCase);
                var trackIds = p.All("id").Select(Ids.TrackGuid).Where(g => g.HasValue).Select(g => g!.Value).ToList();
                var albumIds = p.All("albumId").Concat(p.All("id")).Select(Ids.AlbumGuid).Where(g => g.HasValue).Select(g => g!.Value).ToList();
                var artistIds = p.All("artistId").Concat(p.All("id")).Select(Ids.ArtistGuid).Where(g => g.HasValue).Select(g => g!.Value).ToList();
                if (trackIds.Count + albumIds.Count + artistIds.Count == 0) throw Missing("id");
                await _library.SetStarredAsync(trackIds, albumIds, artistIds, starred).ConfigureAwait(false);
                return new JsonObject();
            }
            case "scrobble":
            {
                var ids = p.All("id").ToList();
                if (ids.Count > MaxScrobbleIds) throw new SubsonicException(SubsonicResponse.ErrGeneric, $"At most {MaxScrobbleIds} ids per scrobble");
                var submission = !string.Equals(p.Get("submission"), "false", StringComparison.OrdinalIgnoreCase);
                if (!submission) return new JsonObject();
                // Optional repeated time= (ms since the Unix epoch), paired with id= by position: a
                // phone that played offline reports when. A retried batch (the reply was lost)
                // repeats the same (device, id, time) and is counted once.
                var times = p.All("time").ToList();
                // Optional repeated noctisScrobble= (a Noctis phone), paired the same way: whether the
                // play passed the scrobble rule and who sends it. Only "computer" goes on to this
                // desktop's Last.fm / ListenBrainz; "phone" (the phone sent it itself), "no" (skipped)
                // and an id without one (an older phone records a play when it starts, so it cannot
                // tell a skip) are counted only. The retry guard above keeps the forward to once too.
                var verdicts = p.All("noctisScrobble").ToList();
                var now = DateTime.UtcNow;
                var user = (ServerUser)ctx.Items["user"]!;
                var keyDevice = ctx.Items["device"] as ServerDevice;
                var who = keyDevice is { } d ? $"{user.Name}/{d.DeviceId}" : user.Name;
                // noctisCounted (a Noctis extension, paired with id= by position; older phones ignore
                // it): whether this library's count holds each play, a retried one counted the first
                // time included. A song this library no longer has does not: the phone keeps that
                // play as its own (NoctisAccountService.PhoneCount). noctisPlayCounts: each song's
                // count here after the plays (-1: no such song), which the phone's count follows.
                var counted = new JsonArray();
                var heldBy = new List<Guid?>();
                for (var i = 0; i < ids.Count; i++)
                {
                    if (Ids.TrackGuid(ids[i]) is not { } g) { counted.Add(false); heldBy.Add(null); continue; }
                    long? ms = i < times.Count && long.TryParse(times[i], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var t) ? t : null;
                    var held = view.TrackById(g) is not null;
                    counted.Add(held);
                    heldBy.Add(held ? g : null);
                    if (ms is not null && !_recentScrobbles.Add($"{who}\n{g:N}\n{ms}")) continue;
                    // Only the main account's plays reach this computer's Last.fm / ListenBrainz (another
                    // account's are its owner's, not this computer's), and only timed ones: the retry
                    // guard needs the time, so an untimed "computer" repeated would be sent each time.
                    var forward = user.IsAdmin && ms is not null && i < verdicts.Count
                        && string.Equals(verdicts[i], "computer", StringComparison.Ordinal);
                    // The phone's play, as its own device's (Statistics shows each device alone).
                    await _library.ScrobbleAsync(g, ScrobbleTime(ms, now), forward, keyDevice?.DeviceId, keyDevice?.DeviceName).ConfigureAwait(false);
                }
                var counts = new JsonArray(heldBy.Select(g => (JsonNode)(g is { } id && view.TrackById(id) is { } song ? song.PlayCount : -1)).ToArray());
                return new JsonObject { ["noctisCounted"] = counted, ["noctisPlayCounts"] = counts };
            }
            case "getplaylists":
                return new JsonObject { ["playlists"] = new JsonObject { ["playlist"] = new JsonArray(snap.Playlists.Select(pl => view.PlaylistObject(pl, (ServerUser)ctx.Items["user"]!)).ToArray()) } };
            case "getplaylist":
            {
                var playlist = view.Playlist(p.Get("id") ?? throw Missing("id")) ?? throw NotFound();
                var obj = view.PlaylistObject(playlist, (ServerUser)ctx.Items["user"]!);
                obj["entry"] = new JsonArray(view.SongsOf(playlist).Select(view.SongObject).ToArray());
                return new JsonObject { ["playlist"] = obj };
            }
            case "createplaylist":
            {
                var existingId = p.Get("playlistId");
                var songIds = p.All("songId").Select(Ids.TrackGuid).Where(g => g.HasValue).Select(g => g!.Value).ToList();
                Playlist result;
                if (existingId is not null)
                {
                    var existing = view.Playlist(existingId) ?? throw NotFound();
                    // Subsonic semantics: createPlaylist with playlistId REPLACES the track list.
                    await _library.UpdatePlaylistAsync(existing.Id, p.Get("name"), songIds, Enumerable.Range(0, existing.TrackIds.Count).ToList()).ConfigureAwait(false);
                    result = (await _library.SnapshotAsync().ConfigureAwait(false)).Playlists.First(x => x.Id == existing.Id);
                }
                else
                {
                    result = await _library.CreatePlaylistAsync(p.Get("name") ?? throw Missing("name"), songIds).ConfigureAwait(false);
                }
                var fresh = new LibraryView(await _library.SnapshotAsync().ConfigureAwait(false));
                var obj = fresh.PlaylistObject(result, (ServerUser)ctx.Items["user"]!);
                obj["entry"] = new JsonArray(fresh.SongsOf(result).Select(fresh.SongObject).ToArray());
                return new JsonObject { ["playlist"] = obj };
            }
            case "updateplaylist":
            {
                var playlist = view.Playlist(p.Get("playlistId") ?? throw Missing("playlistId")) ?? throw NotFound();
                var add = p.All("songIdToAdd").Select(Ids.TrackGuid).Where(g => g.HasValue).Select(g => g!.Value).ToList();
                var remove = p.All("songIndexToRemove").Select(s => int.TryParse(s, out var i) ? i : -1).Where(i => i >= 0).ToList();
                await _library.UpdatePlaylistAsync(playlist.Id, p.Get("name"), add, remove).ConfigureAwait(false);
                return new JsonObject();
            }
            case "deleteplaylist":
            {
                var playlist = view.Playlist(p.Get("id") ?? throw Missing("id")) ?? throw NotFound();
                await _library.DeletePlaylistAsync(playlist.Id).ConfigureAwait(false);
                return new JsonObject();
            }
            case "getartistinfo":
            case "getartistinfo2":
                return new JsonObject { [method.Equals("getartistinfo", StringComparison.OrdinalIgnoreCase) ? "artistInfo" : "artistInfo2"] = new JsonObject() };
            case "getalbuminfo":
            case "getalbuminfo2":
                return new JsonObject { [method.Equals("getalbuminfo", StringComparison.OrdinalIgnoreCase) ? "albumInfo" : "albumInfo2"] = new JsonObject() };
            case "getscanstatus":
                // noctisPlayed (a Noctis extension): the catalog's songs carry "played" when played
                // here, so a song without it has no play left here (a phone takes that over).
                return new JsonObject { ["scanStatus"] = new JsonObject { ["scanning"] = _library.IsScanning, ["count"] = snap.Tracks.Count, ["noctisPlayed"] = true } };
            // ── Pick Up on Computer: the standard play-queue calls. A phone saves its queue (the inbox
            // keeps it for the desktop's window to offer); getPlayQueue hands it back to any client. ──
            case "saveplayqueue":
            {
                var ids = p.All("id").Select(Ids.TrackGuid).Where(g => g.HasValue).Select(g => g!.Value);
                var current = Ids.TrackGuid(p.Get("current"));
                long.TryParse(p.Get("position"), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var position);
                // noctisAgeMs (Noctis extension): how long ago the phone captured it, so its clock never matters.
                long.TryParse(p.Get("noctisAgeMs"), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var age);
                var device = ctx.Items["device"] is ServerDevice d ? d.DeviceName : ((ServerUser)ctx.Items["user"]!).Name;
                // An empty save leaves nothing to offer (Subsonic's clears the queue).
                if (PhoneHandoff.FromWire(ids, current, position, age, DateTime.UtcNow, device) is { } handoff)
                    await _library.SavePlayQueueAsync(handoff).ConfigureAwait(false);
                return new JsonObject();
            }
            case "getplayqueue":
            {
                if (_library.PlayQueue is not { } queue) return new JsonObject();
                var entries = queue.TrackIds.Select(view.TrackById).Where(t => t != null).Select(t => (JsonNode)view.SongObject(t!)).ToArray();
                return new JsonObject
                {
                    ["playQueue"] = new JsonObject
                    {
                        ["current"] = Ids.TrackId(queue.CurrentId),
                        ["position"] = queue.PositionMs,
                        ["username"] = ((ServerUser)ctx.Items["user"]!).Name,
                        ["changed"] = queue.SavedUtc.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                        ["changedBy"] = queue.DeviceName,
                        ["entry"] = new JsonArray(entries),
                    },
                };
            }
            case "getlyrics":
                return new JsonObject { ["lyrics"] = new JsonObject() };
            // ── Noctis extension: a song's lyrics as the desktop has them (sidecars + stored text) ──
            case "getnoctislyrics":
            {
                var track = Ids.Track(snap, p.Get("id") ?? throw Missing("id")) ?? throw NotFound();
                return new JsonObject { ["noctisLyrics"] = LyricsObject(track, LyricsCacheDirectory) };
            }
            case "getbookmarks":
                return new JsonObject { ["bookmarks"] = new JsonObject() };
            case "getinternetradiostations":
                return new JsonObject { ["internetRadioStations"] = new JsonObject() };
            case "getpodcasts":
                return new JsonObject { ["podcasts"] = new JsonObject() };

            // ── Noctis extension: Account & Sync ledger (see Services/Sync) ──
            case "getnoctissyncstatus":
            {
                var sync = _sync;
                var enabled = sync is { IsEnabled: true };
                var status = new JsonObject
                {
                    ["enabled"] = enabled,
                    ["seq"] = enabled ? sync!.CurrentSeq : 0,
                    ["device"] = sync?.DeviceId ?? string.Empty,
                    ["name"] = sync?.DeviceName ?? string.Empty,
                    ["devices"] = new JsonArray((enabled ? sync!.Devices() : Array.Empty<Sync.SyncDevice>())
                        .Select(d => (JsonNode)new JsonObject
                        {
                            ["id"] = d.Id, ["name"] = d.Name,
                            ["lastSeen"] = d.LastSeenUtc.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                            ["lastSeq"] = d.LastSeq,
                        }).ToArray()),
                };
                // The phone reads it each sync (sync on or off), so a renamed profile reaches it.
                if (DisplayName() is { } displayName) status["displayName"] = displayName;
                // Where this computer sends a phone's plays (the phone's Scrobbling page). Absent: it
                // sends them nowhere (a host without scrobbling, or an older desktop). Only the main
                // account's plays are forwarded (see "scrobble"), so only it is told the services.
                if (_library.ScrobbleServices is { } services && ctx.Items["user"] is ServerUser { IsAdmin: true })
                {
                    var scrobbling = new JsonObject { ["lastFm"] = services.LastFm, ["listenBrainz"] = services.ListenBrainz };
                    // Its "Don't scrobble" songs, albums and artists, which a phone sending its plays
                    // itself (From This Phone) leaves out too. Absent: an older desktop, and older
                    // phones ignore it.
                    if (await _library.ScrobbleExcludedKeysAsync().ConfigureAwait(false) is { } excluded)
                        scrobbling["excluded"] = new JsonArray(excluded.Where(k => !string.IsNullOrWhiteSpace(k) && k.Length <= Noctis.Mobile.Services.Account.ComputerScrobbling.MaxExcludedKeyLength)
                            .Take(Noctis.Mobile.Services.Account.ComputerScrobbling.MaxExcluded).Select(k => (JsonNode)k).ToArray());
                    status["scrobbling"] = scrobbling;
                }
                return new JsonObject { ["noctisSync"] = status };
            }
            case "getnoctissyncchanges":
            {
                var sync = RequireSync();
                var since = long.TryParse(p.Get("since"), out var s) && s >= 0 ? s : 0;
                // A device key names its device; only password / account-key callers say who they are.
                var keyDevice = ctx.Items["device"] as ServerDevice;
                HashSet<string>? taken = null;
                var device = keyDevice?.DeviceId ?? ClaimedSyncDevice(ctx, sync, p.Get("device"), "device", ref taken);
                var changes = await sync.GetChangesAsync(since, device, keyDevice?.DeviceName ?? CleanDeviceName(p.Get("name")), ctx.RequestAborted).ConfigureAwait(false);
                return new JsonObject
                {
                    ["noctisSync"] = new JsonObject
                    {
                        // Truncated page: seq = the last delivered item's, more = true; ask again from seq.
                        ["seq"] = changes.Seq,
                        ["more"] = changes.More,
                        ["items"] = new JsonArray(changes.Items.Select(SyncItemToJson).ToArray()),
                    },
                };
            }
            case "pushnoctissyncchanges":
            {
                var sync = RequireSync();
                var body = await ReadJsonBodyAsync(ctx).ConfigureAwait(false) ?? p.Get("payload") ?? throw Missing("payload");
                JsonNode? root;
                try { root = JsonNode.Parse(body); }
                catch (System.Text.Json.JsonException) { throw new SubsonicException(SubsonicResponse.ErrGeneric, "Malformed sync payload"); }
                var obj = root as JsonObject ?? throw new SubsonicException(SubsonicResponse.ErrGeneric, "Malformed sync payload");
                var keyDevice = ctx.Items["device"] as ServerDevice;
                HashSet<string>? taken = null;
                var device = keyDevice?.DeviceId ?? ClaimedSyncDevice(ctx, sync, StringOf(obj["device"]) ?? p.Get("device"), "device", ref taken);
                var name = keyDevice?.DeviceName ?? CleanDeviceName(StringOf(obj["name"]) ?? p.Get("name"));
                var items = new List<Sync.SyncItem>();
                if (obj["items"] is JsonArray arr)
                {
                    if (arr.Count > MaxSyncPushItems)
                        throw new SubsonicException(SubsonicResponse.ErrGeneric, $"Too many items in one push (at most {MaxSyncPushItems}); send them in smaller batches.");
                    foreach (var node in arr)
                    {
                        if (node is not JsonObject item) continue;
                        var kind = StringOf(item["kind"]);
                        var id = StringOf(item["id"]);
                        if (string.IsNullOrWhiteSpace(kind) || string.IsNullOrWhiteSpace(id)) continue;
                        var payloadNode = item["payload"];
                        var payload = payloadNode is null ? "{}" : payloadNode.GetValueKind() == System.Text.Json.JsonValueKind.String ? payloadNode.GetValue<string>() : payloadNode.ToJsonString();
                        // No offset in the stamp = UTC (never the server's local zone). The sync
                        // service clamps it and validates the payload.
                        var updated = DateTime.TryParse(StringOf(item["updatedUtc"]), System.Globalization.CultureInfo.InvariantCulture,
                            System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var dt) ? dt : DateTime.UtcNow;
                        var itemDevice = keyDevice is not null || StringOf(item["device"]) is not { } claimed || claimed == device
                            ? device
                            : ClaimedSyncDevice(ctx, sync, claimed, "items[].device", ref taken);
                        items.Add(new Sync.SyncItem(kind, id, payload, updated, itemDevice, 0));
                    }
                }
                var applied = await sync.PushAsync(device, name, items, _library, ctx.RequestAborted).ConfigureAwait(false);
                return new JsonObject { ["noctisSync"] = new JsonObject { ["applied"] = applied, ["received"] = items.Count, ["seq"] = sync.CurrentSeq } };
            }

            // ── Noctis extension: play history between linked computers (Sync.PlaySync) ──
            // noctisPlays: the caller's day digests in, the days that differ and this computer's
            // plays and removals of them out. pushNoctisPlays: the caller's plays and removals of
            // those days in. A computer from before these answers "Unknown method".
            case "noctisplays":
            {
                var sync = RequireSync();
                var history = _library.PlayHistory ?? throw new SubsonicException(SubsonicResponse.ErrGeneric, "This computer keeps no play history.");
                var obj = await JsonBodyAsync(ctx, p).ConfigureAwait(false);
                var theirs = Sync.PlaySync.ReadDigests(obj["digests"]);
                var after = obj["after"] is JsonValue a && a.TryGetValue<int>(out var day) ? day : 0;
                var page = Sync.PlaySync.Page(history.Events, history.RemovedPlays, history.DeviceNames, theirs, after, sync.DeviceId, sync.DeviceName);
                return new JsonObject { ["noctisPlays"] = Sync.PlaySync.PageToJson(page) };
            }
            case "pushnoctisplays":
            {
                var sync = RequireSync();
                if (_library.PlayHistory is null) throw new SubsonicException(SubsonicResponse.ErrGeneric, "This computer keeps no play history.");
                var obj = await JsonBodyAsync(ctx, p).ConfigureAwait(false);
                if (obj["plays"] is JsonArray { Count: > Sync.PlaySync.MaxPlaysPerPush } || obj["removed"] is JsonArray { Count: > Sync.PlaySync.MaxRemovedPerPush })
                    throw new SubsonicException(SubsonicResponse.ErrGeneric, $"Too many plays in one push (at most {Sync.PlaySync.MaxPlaysPerPush}); send them in smaller batches.");
                var now = DateTime.UtcNow;
                var result = await _library.MergePlaysAsync(Sync.PlaySync.ReadPlays(obj["plays"], now), Sync.PlaySync.ReadRemoved(obj["removed"], now),
                    Sync.PlaySync.ReadDevices(obj["devices"]), sync.DeviceId).ConfigureAwait(false);
                // The changed counts into the ledger now, before the caller pulls it (PlaySync, counts).
                if (result.Recounted is { Count: > 0 } recounted) sync.RecordTrackStates(recounted);
                return new JsonObject { ["noctisPlays"] = new JsonObject { ["added"] = result.Added, ["updated"] = result.Updated, ["removed"] = result.Removed.Count } };
            }
        }
        return null;
    }

    /// <summary>
    /// The sync device a password or account-key caller names (a device key names its own):
    /// the same id rule as sign-in, and never this computer's own id or a device signed in to
    /// another account, whose ledger checkpoint and changes are not the caller's to write.
    /// </summary>
    /// <param name="taken">Those other ids, looked up on first use and reused for the rest of the request.</param>
    private string ClaimedSyncDevice(HttpContext ctx, Sync.ILibrarySyncService sync, string? claimed, string parameter, ref HashSet<string>? taken)
    {
        if (claimed is null) throw Missing(parameter);
        if (!DeviceIdPattern.IsMatch(claimed))
            throw new SubsonicException(SubsonicResponse.ErrMissingParameter, $"Parameter '{parameter}' must be 8–64 letters, digits, '-' or '_'");
        if (taken is null)
        {
            var user = (ServerUser)ctx.Items["user"]!;
            taken = new HashSet<string>(_users.Devices()
                .Where(d => !string.Equals(d.User, user.Name, StringComparison.OrdinalIgnoreCase))
                .Select(d => d.DeviceId), StringComparer.OrdinalIgnoreCase) { sync.DeviceId };
        }
        if (taken.Contains(claimed))
            throw new SubsonicException(SubsonicResponse.ErrMissingParameter, $"Parameter '{parameter}' names another device");
        return claimed;
    }

    /// <summary>A JSON string member, or null when absent or not a string (never throws on a number/object).</summary>
    private static string? StringOf(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    /// <summary>Device name as shown in Settings: control and format characters (bidi overrides,
    /// zero-width) dropped, trimmed, 1–64 chars; null when that leaves nothing valid.</summary>
    internal static string? CleanDeviceName(string? raw)
    {
        if (raw is null) return null;
        var clean = new string(raw.Where(c => !char.IsControl(c)
            && char.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.Format).ToArray()).Trim();
        return clean.Length is >= 1 and <= 64 ? clean : null;
    }

    private static readonly DateTime OldestPlay = new(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>scrobble time= (ms since the epoch) → UTC, never in the future; missing, invalid or before 2000 → now.</summary>
    internal static DateTime ScrobbleTime(long? ms, DateTime now)
    {
        if (ms is not { } value) return now;
        DateTime played;
        try { played = DateTimeOffset.FromUnixTimeMilliseconds(value).UtcDateTime; }
        catch (ArgumentOutOfRangeException) { return now; }
        return played < OldestPlay ? now : played > now ? now : played;
    }

    private readonly RecentKeys _recentScrobbles = new(20_000);

    /// <summary>Bounded set of recently seen keys, oldest forgotten first (in memory: a restart forgets it).</summary>
    private sealed class RecentKeys(int capacity)
    {
        private readonly HashSet<string> _set = new(StringComparer.Ordinal);
        private readonly Queue<string> _order = new();

        /// <summary>False when <paramref name="key"/> was already seen.</summary>
        public bool Add(string key)
        {
            lock (_set)
            {
                if (!_set.Add(key)) return false;
                _order.Enqueue(key);
                while (_order.Count > capacity) _set.Remove(_order.Dequeue());
                return true;
            }
        }
    }

    private Sync.ILibrarySyncService RequireSync() =>
        _sync is { IsEnabled: true } sync
            ? sync
            : throw new SubsonicException(SubsonicResponse.ErrNotAuthorized, "Sync is turned off on this computer (Settings → Account & Devices).");

    private static JsonNode SyncItemToJson(Sync.SyncItem item)
    {
        JsonNode payload;
        try { payload = JsonNode.Parse(item.Payload) ?? new JsonObject(); }
        catch (System.Text.Json.JsonException) { payload = JsonValue.Create(item.Payload)!; }
        return new JsonObject
        {
            ["kind"] = item.Kind,
            ["id"] = item.Id,
            ["payload"] = payload,
            ["updatedUtc"] = item.UpdatedUtc.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            ["device"] = item.Device,
            ["seq"] = item.Seq,
        };
    }

    /// <summary>A JSON object request body (the play sync calls), or the "payload" parameter.</summary>
    private static async Task<JsonObject> JsonBodyAsync(HttpContext ctx, Params p)
    {
        var body = await ReadJsonBodyAsync(ctx).ConfigureAwait(false) ?? p.Get("payload") ?? throw Missing("payload");
        try { return JsonNode.Parse(body) as JsonObject ?? throw new SubsonicException(SubsonicResponse.ErrGeneric, "Malformed sync payload"); }
        catch (System.Text.Json.JsonException) { throw new SubsonicException(SubsonicResponse.ErrGeneric, "Malformed sync payload"); }
    }

    /// <summary>Raw JSON request body for the sync push (form/query posts are handled by <see cref="ReadParamsAsync"/>).</summary>
    private static async Task<string?> ReadJsonBodyAsync(HttpContext ctx)
    {
        if (!HttpMethods.IsPost(ctx.Request.Method) || ctx.Request.HasFormContentType) return null;
        var contentType = ctx.Request.ContentType ?? string.Empty;
        if (!contentType.Contains("json", StringComparison.OrdinalIgnoreCase) && !contentType.Contains("text/plain", StringComparison.OrdinalIgnoreCase))
            return null;
        var sizeFeature = ctx.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
        if (sizeFeature is { IsReadOnly: false }) sizeFeature.MaxRequestBodySize = MaxSyncPushBytes;
        using var reader = new StreamReader(ctx.Request.Body, System.Text.Encoding.UTF8);
        string body;
        try { body = await reader.ReadToEndAsync(ctx.RequestAborted).ConfigureAwait(false); }
        catch (BadHttpRequestException)
        {
            throw new SubsonicException(SubsonicResponse.ErrGeneric, $"Sync push too large (at most {MaxSyncPushBytes / (1024 * 1024)} MB); send it in smaller batches.");
        }
        return string.IsNullOrWhiteSpace(body) ? null : body;
    }

    private static JsonObject UserObject(ServerUser user) => new()
    {
        ["username"] = user.Name,
        ["scrobblingEnabled"] = !user.IsGuest,
        ["adminRole"] = user.IsAdmin,
        ["settingsRole"] = false,
        ["downloadRole"] = user.CanDownload,
        ["uploadRole"] = false,
        ["playlistRole"] = !user.IsGuest,
        ["coverArtRole"] = false,
        ["commentRole"] = false,
        ["podcastRole"] = false,
        ["streamRole"] = true,
        ["jukeboxRole"] = false,
        ["shareRole"] = false,
        ["videoConversionRole"] = false,
        ["folder"] = new JsonArray(1),
    };

    // ── Params ──────────────────────────────────────────────────────────────

    private sealed class Params
    {
        private readonly Dictionary<string, List<string>> _values = new(StringComparer.OrdinalIgnoreCase);
        public void Add(string key, string value) { if (!_values.TryGetValue(key, out var l)) _values[key] = l = new(); l.Add(value); }
        public string? Get(string key) => _values.TryGetValue(key, out var l) && l.Count > 0 ? l[0] : null;
        public IEnumerable<string> All(string key) => _values.TryGetValue(key, out var l) ? l : Enumerable.Empty<string>();
        public int Int(string key, int fallback) => int.TryParse(Get(key), out var i) ? i : fallback;
    }

    private static async Task<Params> ReadParamsAsync(HttpContext ctx)
    {
        var p = new Params();
        foreach (var (k, v) in ctx.Request.Query) foreach (var s in v) if (s is not null) p.Add(k, s);
        if (HttpMethods.IsPost(ctx.Request.Method) && ctx.Request.HasFormContentType)
        {
            var form = await ctx.Request.ReadFormAsync().ConfigureAwait(false);
            foreach (var (k, v) in form) foreach (var s in v) if (s is not null) p.Add(k, s);
        }
        return p;
    }

    private static async Task WriteAsync(HttpContext ctx, (string Body, string ContentType) response, int status)
    {
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = response.ContentType;
        await ctx.Response.WriteAsync(response.Body).ConfigureAwait(false);
    }
}

/// <summary>Subsonic ids for library entities: prefixed GUIDs so a client can never confuse kinds.</summary>
internal static class Ids
{
    public static string TrackId(Guid id) => "tr-" + id.ToString("N");
    public static string AlbumId(Guid id) => "al-" + id.ToString("N");
    public static string ArtistId(Artist a) => "ar-" + a.Id.ToString("N");
    public static string PlaylistId(Guid id) => "pl-" + id.ToString("N");

    public static Guid? TrackGuid(string? id) => Parse(id, "tr-");
    public static Guid? AlbumGuid(string? id) => Parse(id, "al-");
    public static Guid? ArtistGuid(string? id) => Parse(id, "ar-");
    public static Guid? PlaylistGuid(string? id) => Parse(id, "pl-");

    private static Guid? Parse(string? id, string prefix)
        => id is not null && id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && Guid.TryParseExact(id[3..], "N", out var g) ? g : null;

    public static Track? Track(LibrarySnapshot s, string id) => TrackGuid(id) is { } g ? s.Tracks.FirstOrDefault(t => t.Id == g) : null;

    /// <summary>Cover art ids may be an album, a track (→ its album) or a playlist (→ first track's album).</summary>
    public static Guid? CoverAlbumId(LibrarySnapshot s, string id)
    {
        if (AlbumGuid(id) is { } a) return a;
        if (TrackGuid(id) is { } t) return s.Tracks.FirstOrDefault(x => x.Id == t)?.AlbumId;
        if (PlaylistGuid(id) is { } p)
        {
            var first = s.Playlists.FirstOrDefault(x => x.Id == p)?.TrackIds.FirstOrDefault();
            return first is { } f ? s.Tracks.FirstOrDefault(x => x.Id == f)?.AlbumId : null;
        }
        return null;
    }
}

/// <summary>Builds Subsonic JSON objects from one library snapshot (lookups are indexed once per request).</summary>
internal sealed class LibraryView
{
    private readonly LibrarySnapshot _s;
    private readonly Dictionary<Guid, Track> _tracks;
    private readonly Dictionary<Guid, Album> _albums;
    private readonly Dictionary<string, Artist> _artistsByName;
    private readonly ILookup<Guid, Track> _tracksByAlbum;

    public LibraryView(LibrarySnapshot s)
    {
        _s = s;
        _tracks = s.Tracks.GroupBy(t => t.Id).ToDictionary(g => g.Key, g => g.First());
        _albums = s.Albums.GroupBy(a => a.Id).ToDictionary(g => g.Key, g => g.First());
        _artistsByName = s.Artists.GroupBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        _tracksByAlbum = s.Tracks.ToLookup(t => t.AlbumId);
    }

    public Artist? Artist(string id) => Ids.ArtistGuid(id) is { } g ? _s.Artists.FirstOrDefault(a => a.Id == g) : null;
    public Album? Album(string id) => Ids.AlbumGuid(id) is { } g && _albums.TryGetValue(g, out var a) ? a : null;
    public Playlist? Playlist(string id) => Ids.PlaylistGuid(id) is { } g ? _s.Playlists.FirstOrDefault(p => p.Id == g) : null;
    public Track? TrackById(Guid id) => _tracks.TryGetValue(id, out var t) ? t : null;

    public IEnumerable<Album> AlbumsOf(Artist artist)
        => _s.Albums.Where(a => string.Equals(a.Artist, artist.Name, StringComparison.OrdinalIgnoreCase)
                             || _tracksByAlbum[a.Id].Any(t => string.Equals(t.AlbumArtist, artist.Name, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(a => a.Year).ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase);

    /// <summary>The album's songs as the desktop album page lists them: a song an album lists on its
    /// own (AlbumSongLink) at the place its link names, not at its own tag's number.</summary>
    public IEnumerable<Track> SongsOf(Album album)
        => LinkedSongsOf(album) is { Count: > 0 } linked
            ? Noctis.Services.AlbumLinks.InEditionOrder(_tracksByAlbum[album.Id], linked, album.EditionPlaces, out _)
            : _tracksByAlbum[album.Id].OrderBy(t => t.DiscNumber).ThenBy(t => t.TrackNumber).ThenBy(t => t.Title, StringComparer.OrdinalIgnoreCase);

    /// <summary>The songs <paramref name="album"/> lists from other albums (Link Tracks From, Discord
    /// 11-11), as the desktop album page shows them: those this snapshot still has.</summary>
    private List<Track> LinkedSongsOf(Album album)
        => album.LinkedTracks.Select(t => TrackById(t.Id)).OfType<Track>().Where(t => t.AlbumId != album.Id).ToList();

    public IEnumerable<Track> SongsOf(Playlist playlist)
        => playlist.TrackIds.Select(id => _tracks.TryGetValue(id, out var t) ? t : null).Where(t => t is not null)!;

    public string? ArtistIdOf(Album album)
        => _artistsByName.TryGetValue(album.Artist ?? "", out var a) ? Ids.ArtistId(a) : null;

    public JsonArray ArtistIndex()
    {
        var groups = _s.Artists
            .OrderBy(a => SortName(a.Name), StringComparer.OrdinalIgnoreCase)
            .GroupBy(a => IndexLetter(SortName(a.Name)))
            .OrderBy(g => g.Key == "#" ? "￿" : g.Key, StringComparer.Ordinal);
        return new JsonArray(groups.Select(g => new JsonObject
        {
            ["name"] = g.Key,
            ["artist"] = new JsonArray(g.Select(ArtistObject).ToArray()),
        }).ToArray());
    }

    private static string SortName(string name)
    {
        foreach (var article in new[] { "The ", "El ", "La ", "Los ", "Las ", "Le ", "Les " })
            if (name.StartsWith(article, StringComparison.OrdinalIgnoreCase) && name.Length > article.Length) return name[article.Length..];
        return name;
    }

    private static string IndexLetter(string sortName)
    {
        var c = sortName.Length > 0 ? char.ToUpperInvariant(sortName[0]) : '#';
        return char.IsLetter(c) ? c.ToString() : "#";
    }

    public JsonObject ArtistObject(Artist a)
    {
        var obj = new JsonObject
        {
            ["id"] = Ids.ArtistId(a),
            ["name"] = a.Name,
            ["albumCount"] = a.AlbumCount > 0 ? a.AlbumCount : AlbumsOf(a).Count(),
        };
        var firstAlbum = AlbumsOf(a).FirstOrDefault();
        if (firstAlbum is not null) obj["coverArt"] = Ids.AlbumId(firstAlbum.Id);
        if (a.IsFavorite) obj["starred"] = DateTime.UtcNow.ToString("O");
        return obj;
    }

    public JsonObject AlbumObject(Album a)
    {
        var songs = _tracksByAlbum[a.Id].ToList();
        // A linked album's count, length and heart cover the linked songs too, as on the desktop.
        var listed = a.HasLinkedTracks ? SongsOf(a).ToList() : songs;
        var obj = new JsonObject
        {
            ["id"] = Ids.AlbumId(a.Id),
            ["name"] = a.Name,
            ["title"] = a.Name,
            ["album"] = a.Name,
            ["artist"] = a.Artist,
            ["isDir"] = true,
            ["coverArt"] = Ids.AlbumId(a.Id),
            ["songCount"] = listed.Count > 0 ? listed.Count : a.TrackCount,
            ["duration"] = (int)(listed.Count > 0 ? listed.Sum(t => t.Duration.TotalSeconds) : a.TotalDuration.TotalSeconds),
            ["playCount"] = songs.Sum(t => (long)t.PlayCount), // long: an int Sum throws on overflow
            ["created"] = (songs.Count > 0 ? songs.Min(t => t.DateAdded) : DateTime.UtcNow).ToString("O"),
        };
        if (ArtistIdOf(a) is { } artistId) { obj["artistId"] = artistId; obj["parent"] = artistId; }
        if (a.Year > 0) obj["year"] = a.Year;
        if (!string.IsNullOrWhiteSpace(a.Genre) && a.Genre != "Unknown") obj["genre"] = a.Genre;
        if (listed.Count > 0 && listed.All(t => t.IsFavorite)) obj["starred"] = DateTime.UtcNow.ToString("O");
        // The albums it lists songs from (additive; older phones ignore it): the phone links the
        // same albums, so its album page lists the same songs.
        if (a.HasLinkedTracks && a.LinkedAlbumIds.Count > 0)
            obj["noctisLinks"] = new JsonArray(a.LinkedAlbumIds.Select(id => (JsonNode)Ids.AlbumId(id)).ToArray());
        // The single songs it lists from other releases (additive; older phones ignore it), each
        // with its place on this album when its link names one (discNumber, track; none = the
        // song's own): the phone links the same songs, so its album page lists them at the same rows.
        if (a.HasLinkedTracks && (a.SongLinkedIds.Count > 0 || a.EditionPlaces.Count > 0))
        {
            var songLinks = new JsonArray();
            foreach (var t in listed.Where(t => t.AlbumId != a.Id && (a.SongLinkedIds.Contains(t.Id) || a.EditionPlaces.ContainsKey(t.Id))))
            {
                var link = new JsonObject { ["id"] = Ids.TrackId(t.Id) };
                if (a.EditionPlaces.TryGetValue(t.Id, out var place)) { link["discNumber"] = place.Disc; link["track"] = place.Number; }
                songLinks.Add(link);
            }
            if (songLinks.Count > 0) obj["noctisSongLinks"] = songLinks;
        }
        return obj;
    }

    public JsonObject SongObject(Track t)
    {
        var obj = new JsonObject
        {
            ["id"] = Ids.TrackId(t.Id),
            ["parent"] = Ids.AlbumId(t.AlbumId),
            ["albumId"] = Ids.AlbumId(t.AlbumId),
            ["isDir"] = false,
            ["title"] = t.Title,
            ["album"] = t.Album,
            ["artist"] = t.Artist,
            ["coverArt"] = Ids.AlbumId(t.AlbumId),
            ["duration"] = (int)t.Duration.TotalSeconds,
            ["size"] = t.FileSize,
            ["contentType"] = NoctisServer.ContentTypeFor(t.FilePath),
            ["suffix"] = Path.GetExtension(t.FilePath).TrimStart('.').ToLowerInvariant(),
            ["path"] = $"{Sanitize(t.Artist)}/{Sanitize(t.Album)}/{Path.GetFileName(t.FilePath)}",
            ["type"] = "music",
            ["playCount"] = t.PlayCount,
            ["created"] = t.DateAdded.ToString("O"),
        };
        // OpenSubsonic's "played": when the song was last played here (a removed play moves it back).
        if (t.LastPlayed is { } played)
            obj["played"] = (played.Kind == DateTimeKind.Local ? played.ToUniversalTime() : DateTime.SpecifyKind(played, DateTimeKind.Utc)).ToString("O");
        if (t.TrackNumber > 0) obj["track"] = t.TrackNumber;
        if (t.DiscNumber > 0) obj["discNumber"] = t.DiscNumber;
        if (t.Year > 0) obj["year"] = t.Year;
        if (!string.IsNullOrWhiteSpace(t.Genre)) obj["genre"] = t.Genre;
        if (t.Bitrate > 0) obj["bitRate"] = t.Bitrate;
        if (t.SampleRate > 0) obj["samplingRate"] = t.SampleRate;
        if (t.Rating > 0) obj["userRating"] = t.Rating;
        if (t.IsFavorite) obj["starred"] = DateTime.UtcNow.ToString("O");
        if (_artistsByName.TryGetValue(t.Artist ?? "", out var artist)) obj["artistId"] = Ids.ArtistId(artist);
        if (ReplayGainObject(t) is { } rg) obj["replayGain"] = rg;
        // OpenSubsonic's explicitStatus: an album that holds the explicit and the clean copy of each
        // song lists both, and only this tells the phone's rows apart (its E badge).
        if (t.IsExplicit) obj["explicitStatus"] = "explicit";
        return obj;
    }

    /// <summary>OpenSubsonic's replayGain for a song whose file has ReplayGain tags (Track's copy of
    /// them), null otherwise: the phone levels a desktop song by it. Additive; older phones ignore it.</summary>
    private static JsonObject? ReplayGainObject(Track t)
    {
        if (t.ReplayGainTrackDb is null && t.ReplayGainAlbumDb is null && t.ReplayGainTrackPeak is null) return null;
        var rg = new JsonObject();
        if (t.ReplayGainTrackDb is { } track) rg["trackGain"] = track;
        if (t.ReplayGainAlbumDb is { } album) rg["albumGain"] = album;
        if (t.ReplayGainTrackPeak is { } peak) rg["trackPeak"] = peak;
        return rg;
    }

    public JsonObject PlaylistObject(Playlist p, ServerUser owner)
    {
        var songs = SongsOf(p).ToList();
        var obj = new JsonObject
        {
            ["id"] = Ids.PlaylistId(p.Id),
            ["name"] = p.Name,
            ["songCount"] = songs.Count,
            ["duration"] = (int)songs.Sum(t => t.Duration.TotalSeconds),
            ["public"] = true,
            ["owner"] = owner.Name,
            ["created"] = p.CreatedAt.ToString("O"),
            ["changed"] = p.ModifiedAt.ToString("O"),
        };
        if (!string.IsNullOrWhiteSpace(p.Description)) obj["comment"] = p.Description;
        if (songs.Count > 0) obj["coverArt"] = Ids.PlaylistId(p.Id);
        return obj;
    }

    // ── Lists & search ──

    /// <summary>True when a stored genre value ("Rock; Pop") holds <paramref name="genre"/>, as
    /// getGenres lists it, or is that exact value (a client that kept the old combined name).</summary>
    public static bool HasGenre(string? value, string? genre)
        => !string.IsNullOrWhiteSpace(genre)
           && (string.Equals(value?.Trim(), genre.Trim(), StringComparison.OrdinalIgnoreCase)
               || Track.SharesGenre(new[] { genre.Trim() }, value));

    public IEnumerable<Album> AlbumList(string type, string? genre, int fromYear, int toYear)
    {
        IEnumerable<Album> all = _s.Albums;
        return type.ToLowerInvariant() switch
        {
            "random" => all.OrderBy(_ => Random.Shared.Next()),
            "newest" => all.OrderByDescending(a => _tracksByAlbum[a.Id].Select(t => t.DateAdded).DefaultIfEmpty(DateTime.MinValue).Max()),
            "frequent" => all.OrderByDescending(a => _tracksByAlbum[a.Id].Sum(t => (long)t.PlayCount)),
            "recent" => all.OrderByDescending(a => _tracksByAlbum[a.Id].Select(t => t.LastPlayed ?? DateTime.MinValue).DefaultIfEmpty(DateTime.MinValue).Max()),
            "starred" => all.Where(a => _tracksByAlbum[a.Id].Any() && _tracksByAlbum[a.Id].All(t => t.IsFavorite)),
            "alphabeticalbyartist" => all.OrderBy(a => a.Artist, StringComparer.OrdinalIgnoreCase).ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase),
            "byyear" => (fromYear <= toYear
                    ? all.Where(a => a.Year >= fromYear && a.Year <= toYear).OrderBy(a => a.Year)
                    : all.Where(a => a.Year >= toYear && a.Year <= fromYear).OrderByDescending(a => a.Year)),
            "bygenre" => all.Where(a => HasGenre(a.Genre, genre) || _tracksByAlbum[a.Id].Any(t => HasGenre(t.Genre, genre))),
            "highest" => all.OrderByDescending(a => _tracksByAlbum[a.Id].Select(t => t.Rating).DefaultIfEmpty(0).Average()),
            _ => all.OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase), // alphabeticalByName
        };
    }

    public IEnumerable<Artist> SearchArtists(string q)
        => q.Length == 0 ? _s.Artists.OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
                         : _s.Artists.Where(a => a.Name.Contains(q, StringComparison.OrdinalIgnoreCase)).OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase);

    public IEnumerable<Album> SearchAlbums(string q)
        => q.Length == 0 ? _s.Albums.OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
                         : _s.Albums.Where(a => a.Name.Contains(q, StringComparison.OrdinalIgnoreCase) || (a.Artist ?? "").Contains(q, StringComparison.OrdinalIgnoreCase))
                             .OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase);

    public IEnumerable<Track> SearchSongs(string q)
        => q.Length == 0 ? _s.Tracks.OrderBy(t => t.Title, StringComparer.OrdinalIgnoreCase)
                         : _s.Tracks.Where(t => t.Title.Contains(q, StringComparison.OrdinalIgnoreCase)
                                             || t.Artist.Contains(q, StringComparison.OrdinalIgnoreCase)
                                             || t.Album.Contains(q, StringComparison.OrdinalIgnoreCase))
                             .OrderBy(t => t.Title, StringComparer.OrdinalIgnoreCase);

    private static string Sanitize(string? s) => string.IsNullOrWhiteSpace(s) ? "Unknown" : string.Concat(s.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
}

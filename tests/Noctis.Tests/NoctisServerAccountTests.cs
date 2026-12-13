using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Noctis.Models;
using Noctis.Services;
using Noctis.Services.Server;
using SkiaSharp;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// The phone account protocol over real Kestrel (plain HTTP on loopback): noctisSignIn trades
/// the password for a per-device key, the key (header or apiKey=) works everywhere, sign-out
/// and account changes revoke it, scrobble honours time=, getCoverArt honours size=, and the
/// login brake holds against parallel guesses.
/// </summary>
public class NoctisServerAccountTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "noctis-acc-" + Guid.NewGuid().ToString("N"));
    private ServerUserStore _users = null!;
    private FakeLibrary _lib = null!;
    private NoctisServer _server = null!;
    private HttpClient _http = null!;
    private static readonly Guid AlbumA = Guid.NewGuid();
    private Track _track = null!;
    private Func<Guid, string, int, System.Threading.CancellationToken, Task<string?>>? _resizer;

    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        _users = new ServerUserStore(Path.Combine(_dir, "users.db"));
        _users.Create("alice", "correct horse", isAdmin: true);

        var audio = Path.Combine(_dir, "song.mp3");
        File.WriteAllBytes(audio, Enumerable.Range(0, 3000).Select(i => (byte)(i % 251)).ToArray());
        var cover = Path.Combine(_dir, "cover.png");
        using (var bmp = new SKBitmap(900, 600))
        {
            bmp.Erase(new SKColor(200, 40, 40));
            using var img = SKImage.FromBitmap(bmp);
            using var png = img.Encode(SKEncodedImageFormat.Png, 100);
            File.WriteAllBytes(cover, png.ToArray());
        }
        _track = new Track { Id = Guid.NewGuid(), Title = "Alpha", Artist = "X", AlbumArtist = "X", Album = "First", AlbumId = AlbumA, FilePath = audio, Duration = TimeSpan.FromSeconds(10), FileSize = 3000 };
        _lib = new FakeLibrary(_track, AlbumA, cover);
        _resizer = new ServerCoverResizer(Path.Combine(_dir, "covers")).ResizeAsync;
        await StartAsync();
    }

    private async Task StartAsync()
    {
        _server = new NoctisServer(_lib, _users, "test", sync: null, coverResizer: (a, p, s, ct) => _resizer!(a, p, s, ct)) { PrivateClientsOnly = true };
        await _server.StartAsync(0, certificate: null, bindAddress: System.Net.IPAddress.Loopback);
        _http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{_server.Port}/") };
    }

    public async ValueTask DisposeAsync()
    {
        _http.Dispose();
        await _server.StopAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch { }
    }

    private static JsonElement Envelope(string json) => JsonDocument.Parse(json).RootElement.GetProperty("subsonic-response");

    private async Task<(JsonElement Body, HttpResponseMessage Response)> SignIn(string password = "correct horse", string user = "alice",
        string deviceId = "phone-0001", string deviceName = "Galaxy S23")
    {
        var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["u"] = user, ["p"] = password, ["deviceId"] = deviceId, ["deviceName"] = deviceName,
            ["f"] = "json", ["c"] = "NoctisAndroid", ["v"] = "1.16.1",
        });
        var res = await _http.PostAsync("rest/noctisSignIn.view", form, TestContext.Current.CancellationToken);
        return (Envelope(await res.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)), res);
    }

    private async Task<string> SignInKey(string deviceId = "phone-0001")
    {
        var (r, _) = await SignIn(deviceId: deviceId);
        Assert.Equal("ok", r.GetProperty("status").GetString());
        return r.GetProperty("noctisSignIn").GetProperty("apiKey").GetString()!;
    }

    private async Task<JsonElement> GetWithHeader(string method, string key, string query = "")
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, $"rest/{method}.view?f=json{(query.Length > 0 ? "&" + query : "")}");
        req.Headers.Add(NoctisServer.KeyHeader, key);
        var res = await _http.SendAsync(req, TestContext.Current.CancellationToken);
        return Envelope(await res.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    private static int ErrorCode(JsonElement r) => r.GetProperty("error").GetProperty("code").GetInt32();

    // ── Sign in by email or username (owner 10-11) ──

    [Fact]
    public async Task SignIn_TheDesktopsProfileName_SignsInToTheMainAccount_AndReturnsItsEmail()
    {
        _lib.ProfileName = "notheartached";

        var (r, _) = await SignIn(user: "NotHeartached");          // any case, as a keyboard capitalises it

        Assert.Equal("ok", r.GetProperty("status").GetString());
        Assert.Equal("alice", r.GetProperty("noctisSignIn").GetProperty("user").GetString());
    }

    [Fact]
    public async Task SignIn_TheAccountNameInAnotherCase_ReturnsTheStoredSpelling()
    {
        var (r, _) = await SignIn(user: "ALICE");
        Assert.Equal("alice", r.GetProperty("noctisSignIn").GetProperty("user").GetString());
    }

    [Fact]
    public async Task SignIn_TheProfileNameWithAWrongPassword_OrAnUnknownName_IsRefused()
    {
        _lib.ProfileName = "notheartached";
        Assert.Equal(40, ErrorCode((await SignIn(user: "notheartached", password: "wrong password")).Body));
        Assert.Equal(40, ErrorCode((await SignIn(user: "somebody")).Body));
    }

    [Fact]
    public async Task SignIn_AnAccountNamedLikeTheProfile_WinsOverTheAlias()
    {
        _users.Create("bob", "another pass");
        _lib.ProfileName = "bob";                                  // "bob" is a real account: it means that account

        var (r, _) = await SignIn(user: "bob", password: "another pass");
        Assert.Equal("bob", r.GetProperty("noctisSignIn").GetProperty("user").GetString());
    }

    [Fact]
    public async Task SignIn_IssuesADeviceKey_ThatWorksForGetUserAndStream()
    {
        var (r, res) = await SignIn();
        Assert.Equal("ok", r.GetProperty("status").GetString());
        Assert.True(res.Headers.CacheControl?.NoStore);
        var s = r.GetProperty("noctisSignIn");
        var key = s.GetProperty("apiKey").GetString()!;
        Assert.StartsWith("nk_", key);
        Assert.Equal("alice", s.GetProperty("user").GetString());
        Assert.False(string.IsNullOrEmpty(s.GetProperty("server").GetString()));
        Assert.False(s.GetProperty("syncEnabled").GetBoolean()); // this server has no sync service

        // Header (the phone's way: no key in any URL) and apiKey= both work.
        Assert.Equal("alice", (await GetWithHeader("getUser", key)).GetProperty("user").GetProperty("username").GetString());
        var viaParam = Envelope(await _http.GetStringAsync($"rest/getUser.view?f=json&apiKey={Uri.EscapeDataString(key)}", TestContext.Current.CancellationToken));
        Assert.Equal("ok", viaParam.GetProperty("status").GetString());

        using var stream = new HttpRequestMessage(HttpMethod.Get, $"rest/stream.view?id=tr-{_track.Id:N}");
        stream.Headers.Add(NoctisServer.KeyHeader, key);
        var audio = await _http.SendAsync(stream, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, audio.StatusCode);
        Assert.Equal(3000, (await audio.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken)).Length);

        // Only the hash is stored; the device is listed with its name.
        var device = Assert.Single(_users.Devices());
        Assert.Equal(("alice", "phone-0001", "Galaxy S23"), (device.User, device.DeviceId, device.DeviceName));
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Assert.DoesNotContain(key, File.ReadAllText(Path.Combine(_dir, "users.db"), System.Text.Encoding.Latin1));
    }

    [Fact]
    public async Task SignIn_AcceptsGetAndEncPassword()
    {
        var hex = Convert.ToHexString(System.Text.Encoding.UTF8.GetBytes("correct horse"));
        var r = Envelope(await _http.GetStringAsync($"rest/noctisSignIn.view?f=json&u=alice&p=enc:{hex}&deviceId=phone-0002&deviceName=Tab", TestContext.Current.CancellationToken));
        Assert.Equal("ok", r.GetProperty("status").GetString());
    }

    [Fact]
    public async Task SignIn_WrongPassword_AndUnknownUser_AnswerTheSame()
    {
        var (wrong, _) = await SignIn(password: "nope nope");
        var (unknown, _) = await SignIn(user: "mallory");
        Assert.Equal(40, ErrorCode(wrong));
        Assert.Equal(ErrorCode(wrong), ErrorCode(unknown));
        Assert.Equal(wrong.GetProperty("error").GetProperty("message").GetString(), unknown.GetProperty("error").GetProperty("message").GetString());
        Assert.Empty(_users.Devices());
    }

    [Theory]
    [InlineData("short", "Phone")]          // deviceId under 8
    [InlineData("has space 123", "Phone")]  // outside [A-Za-z0-9_-]
    [InlineData("phone-0001\n", "Phone")]   // trailing newline
    [InlineData("phone-0001", "")]           // empty name
    [InlineData("phone-0001", "\u0007\u0008")] // only control characters
    public async Task SignIn_RejectsBadDeviceFields(string deviceId, string deviceName)
    {
        var (r, _) = await SignIn(deviceId: deviceId, deviceName: deviceName);
        Assert.Equal(10, ErrorCode(r));
        Assert.Empty(_users.Devices());
    }

    [Fact]
    public async Task SignIn_StripsControlCharacters_AndRefusesAKey()
    {
        await SignIn(deviceName: "Pix\u0007el 8\n");
        Assert.Equal("Pixel 8", Assert.Single(_users.Devices()).DeviceName);
        Assert.Equal(new string('x', 64), NoctisServer.CleanDeviceName(new string('x', 64)));
        Assert.Null(NoctisServer.CleanDeviceName(new string('x', 65)));
        // Format characters too: a right-to-left override, zero-width space/joiner, BOM.
        Assert.Equal("Pixel 8", NoctisServer.CleanDeviceName("‮Pix​el‍ 8﻿ "));
        Assert.Null(NoctisServer.CleanDeviceName("‮​⁦ "));

        var key = _users.RegenerateApiKey("alice");
        var withKey = Envelope(await _http.GetStringAsync($"rest/noctisSignIn.view?f=json&apiKey={key}&deviceId=phone-0003&deviceName=X", TestContext.Current.CancellationToken));
        Assert.Equal(42, ErrorCode(withKey));
    }

    [Fact]
    public async Task SignIn_CountsTowardTheLoginBrake()
    {
        for (var i = 0; i < LoginThrottle.MaxFailures; i++) await SignIn(password: "wrong one");
        var (r, res) = await SignIn();
        Assert.Equal(HttpStatusCode.TooManyRequests, res.StatusCode);
        Assert.Equal(40, ErrorCode(r));
    }

    [Fact]
    public async Task ParallelWrongPasswords_GetAtMostMaxFailuresGuesses()
    {
        // Check → verify → record used to be three steps, so N parallel requests all passed the
        // check and each got a guess. Attempts are now reserved before the password is verified.
        var responses = await Task.WhenAll(Enumerable.Range(0, 24).Select(_ => SignIn(password: "wrong one")));
        Assert.Equal(LoginThrottle.MaxFailures, responses.Count(r => r.Response.StatusCode == HttpStatusCode.OK));
        Assert.Equal(24 - LoginThrottle.MaxFailures, responses.Count(r => r.Response.StatusCode == HttpStatusCode.TooManyRequests));
    }

    [Fact]
    public async Task LoginBrake_CountsTheProfileNameAlias_AgainstTheAccountItMeans()
    {
        // The profile name signs in to the main account, so guesses under it are guesses at
        // that account's password: one brake for both names, not eight guesses under each.
        _lib.ProfileName = "notheartached";
        for (var i = 0; i < LoginThrottle.MaxFailures; i++) await SignIn(user: "NotHeartached", password: "wrong one");

        var (r, res) = await SignIn(user: "alice"); // the right password: locked all the same
        Assert.Equal(HttpStatusCode.TooManyRequests, res.StatusCode);
        Assert.Equal(40, ErrorCode(r));
    }

    [Fact]
    public async Task PasswordChecks_RunAFewAtATime_SoAFloodOfMadeUpNamesCannotPegTheCpu()
    {
        // Every password request costs one PBKDF2 (100k rounds, tens of ms of CPU) — for unknown
        // names too, so timing does not reveal accounts. The login brake is per name, so a flood
        // of made-up names is never throttled: without a cap it ran one PBKDF2 per thread at once.
        var responses = await Task.WhenAll(Enumerable.Range(0, 32).Select(i => SignIn(user: $"nobody-{i}", password: "wrong one")));
        Assert.All(responses, r => Assert.Equal(40, ErrorCode(r.Body)));
        Assert.InRange(_server.PeakPasswordChecks, 1, NoctisServer.MaxConcurrentPasswordChecks);
    }

    [Fact]
    public async Task SignInAgain_FromTheSameDevice_ReplacesItsKey()
    {
        var first = await SignInKey();
        var second = await SignInKey();
        Assert.NotEqual(first, second);
        Assert.Equal(40, ErrorCode(await GetWithHeader("getUser", first)));
        Assert.Equal("ok", (await GetWithHeader("getUser", second)).GetProperty("status").GetString());
        Assert.Single(_users.Devices());
    }

    [Fact]
    public async Task SignOut_RevokesTheCallingKey_Only()
    {
        var phone = await SignInKey("phone-0001");
        var tablet = await SignInKey("tablet-0001");
        Assert.Equal("ok", (await GetWithHeader("noctisSignOut", phone)).GetProperty("status").GetString());
        Assert.Equal(40, ErrorCode(await GetWithHeader("getUser", phone)));
        Assert.Equal("ok", (await GetWithHeader("getUser", tablet)).GetProperty("status").GetString());

        // The account's own key is not a device: nothing to sign out.
        var account = _users.RegenerateApiKey("alice");
        Assert.Equal(42, ErrorCode(await GetWithHeader("noctisSignOut", account)));
    }

    [Fact]
    public async Task HeaderKey_WinsOverApiKeyParam_ButStillConflictsWithAPassword()
    {
        var key = await SignInKey();
        Assert.Equal("ok", (await GetWithHeader("getUser", key, "apiKey=nk_garbage")).GetProperty("status").GetString());
        Assert.Equal(43, ErrorCode(await GetWithHeader("getUser", key, "u=alice&p=correct%20horse")));
    }

    [Fact]
    public async Task ParkedSignIn_RefusesSignInAndDeviceKeys_ButAccountAuthStillStreams()
    {
        // A phone signed in under an earlier build; this build's desktop parks the account features.
        var deviceKey = await SignInKey();
        var account = _users.RegenerateApiKey("alice");
        _http.Dispose();
        await _server.StopAsync();
        _server = new NoctisServer(_lib, _users, "test", sync: null) { PrivateClientsOnly = true, DeviceSignInEnabled = false };
        await _server.StartAsync(0, certificate: null, bindAddress: System.Net.IPAddress.Loopback);
        _http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{_server.Port}/") };

        var (r, _) = await SignIn(deviceId: "phone-0003");
        Assert.Equal(0, ErrorCode(r));
        Assert.Contains("Unknown method", r.GetProperty("error").GetProperty("message").GetString());
        Assert.Equal(0, ErrorCode(await GetWithHeader("noctisSignOut", deviceKey)));
        Assert.Equal(40, ErrorCode(await GetWithHeader("getUser", deviceKey)));
        Assert.Single(_users.Devices()); // nothing issued or revoked

        // Password and account-key clients (v1.5.7 behaviour) are untouched.
        Assert.Equal("ok", (await GetWithHeader("getUser", account)).GetProperty("status").GetString());
        var viaPassword = Envelope(await _http.GetStringAsync("rest/getUser.view?f=json&u=alice&p=correct%20horse", TestContext.Current.CancellationToken));
        Assert.Equal("ok", viaPassword.GetProperty("status").GetString());
        using var stream = new HttpRequestMessage(HttpMethod.Get, $"rest/stream.view?id=tr-{_track.Id:N}");
        stream.Headers.Add(NoctisServer.KeyHeader, account);
        Assert.Equal(HttpStatusCode.OK, (await _http.SendAsync(stream, TestContext.Current.CancellationToken)).StatusCode);
    }

    [Fact]
    public async Task DeletingTheUser_OrChangingItsPassword_RevokesItsKeys()
    {
        var key = await SignInKey();
        var account = _users.RegenerateApiKey("alice");
        _users.ChangePassword("alice", "battery staple");
        Assert.Equal(40, ErrorCode(await GetWithHeader("getUser", key)));
        Assert.Equal(40, ErrorCode(await GetWithHeader("getUser", account)));
        Assert.Empty(_users.Devices());

        _users.IssueDeviceKey("alice", "phone-0009", "P");
        Assert.True(_users.Delete("alice"));
        Assert.Empty(_users.Devices());
    }

    [Fact]
    public void DeviceKeys_AreCappedPerUser_LeastRecentlyUsedGoesFirst()
    {
        var first = _users.IssueDeviceKey("alice", "device-00", "D0");
        for (var i = 1; i <= ServerUserStore.MaxDevicesPerUser; i++)
            _users.IssueDeviceKey("alice", $"device-{i:00}", $"D{i}");
        Assert.Equal(ServerUserStore.MaxDevicesPerUser, _users.Devices().Count);
        Assert.Null(_users.ByApiKey(first)); // the oldest was signed out
        Assert.DoesNotContain(_users.Devices(), d => d.DeviceId == "device-00");
    }

    [Fact]
    public async Task Scrobble_LogsThePlay_AsThePhonesOwn()
    {
        var key = await SignInKey("phone-0042");
        await GetWithHeader("scrobble", key, $"submission=true&id=tr-{_track.Id:N}&time={DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeMilliseconds()}");

        var (device, name) = Assert.Single(_lib.ScrobbleDevices);
        Assert.Equal("phone-0042", device);
        Assert.False(string.IsNullOrEmpty(name));
    }

    [Fact]
    public async Task Scrobble_Time_SetsWhenItWasPlayed_ClampsTheFuture_AndCountsRetriesOnce()
    {
        var key = await SignInKey();
        var other = Guid.NewGuid();
        var played = DateTimeOffset.UtcNow.AddHours(-3).ToUnixTimeMilliseconds();
        var future = DateTimeOffset.UtcNow.AddDays(30).ToUnixTimeMilliseconds();
        var query = $"submission=true&id=tr-{_track.Id:N}&time={played}&id=tr-{other:N}&time={future}";
        var before = DateTime.UtcNow;
        Assert.Equal("ok", (await GetWithHeader("scrobble", key, query)).GetProperty("status").GetString());

        Assert.Equal(2, _lib.Scrobbles.Count);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(played).UtcDateTime, _lib.Scrobbles[0].Played);
        Assert.InRange(_lib.Scrobbles[1].Played, before.AddSeconds(-1), DateTime.UtcNow); // future → now

        // The phone retries the same batch (its reply was lost): not counted again.
        await GetWithHeader("scrobble", key, query);
        Assert.Equal(2, _lib.Scrobbles.Count);

        // Invalid or missing time → now; no time never dedupes (plain Subsonic clients).
        await GetWithHeader("scrobble", key, $"submission=true&id=tr-{_track.Id:N}&time=abc");
        await GetWithHeader("scrobble", key, $"submission=true&id=tr-{_track.Id:N}");
        await GetWithHeader("scrobble", key, $"submission=true&id=tr-{_track.Id:N}");
        Assert.Equal(5, _lib.Scrobbles.Count);
        Assert.All(_lib.Scrobbles.Skip(2), s => Assert.InRange(s.Played, before.AddSeconds(-1), DateTime.UtcNow));

        // Too many ids: a form POST (a query string this long would exceed Kestrel's request-line limit).
        var fields = Enumerable.Range(0, NoctisServer.MaxScrobbleIds + 1).Select(_ => new KeyValuePair<string, string>("id", $"tr-{_track.Id:N}"))
            .Append(new("submission", "true")).Append(new("f", "json"));
        using var post = new HttpRequestMessage(HttpMethod.Post, "rest/scrobble.view") { Content = new FormUrlEncodedContent(fields) };
        post.Headers.Add(NoctisServer.KeyHeader, key);
        var tooMany = await _http.SendAsync(post, TestContext.Current.CancellationToken);
        Assert.Equal(0, ErrorCode(Envelope(await tooMany.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))));
        Assert.Equal(5, _lib.Scrobbles.Count);
    }

    [Fact]
    public async Task Scrobble_ForwardsOnlyComputerVerdicts_OnceEvenWhenRetried_AndAnOldPhoneIsOnlyCounted()
    {
        var key = await SignInKey();
        var t0 = DateTimeOffset.UtcNow.AddHours(-2).ToUnixTimeMilliseconds();
        string Play(long time, string? verdict) => $"&id=tr-{_track.Id:N}&time={time}" + (verdict is null ? "" : $"&noctisScrobble={verdict}");

        // Counted in Through Computer mode, sent by the phone itself, skipped.
        var query = "submission=true" + Play(t0, "computer") + Play(t0 + 1, "phone") + Play(t0 + 2, "no");
        await GetWithHeader("scrobble", key, query);
        Assert.Equal(3, _lib.Scrobbles.Count);                                   // all three are counted
        var forwarded = Assert.Single(_lib.Forwarded);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(t0).UtcDateTime, forwarded.Played);   // at the phone's time

        await GetWithHeader("scrobble", key, query);                             // a retried batch
        Assert.Equal(3, _lib.Scrobbles.Count);
        Assert.Single(_lib.Forwarded);

        // An older phone sends no verdict: it records a play when it starts, so it may be a skip.
        await GetWithHeader("scrobble", key, "submission=true" + Play(t0 + 3, null));
        Assert.Equal(4, _lib.Scrobbles.Count);
        Assert.Single(_lib.Forwarded);
        // Ids without a verdict next to ones with: unpaired ones are not forwarded.
        await GetWithHeader("scrobble", key, $"submission=true&id=tr-{_track.Id:N}&time={t0 + 4}&noctisScrobble=COMPUTER&id=tr-{_track.Id:N}&time={t0 + 5}");
        Assert.Equal(6, _lib.Scrobbles.Count);
        Assert.Single(_lib.Forwarded);
    }

    [Fact]
    public async Task Scrobble_AnotherAccountsComputerPlays_AreCountedButNeverReachTheOwnersLastFm()
    {
        _users.Create("bob", "another pass");
        var (signIn, _) = await SignIn(user: "bob", password: "another pass", deviceId: "phone-0002");
        var key = signIn.GetProperty("noctisSignIn").GetProperty("apiKey").GetString()!;
        var t0 = DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeMilliseconds();

        await GetWithHeader("scrobble", key, $"submission=true&id=tr-{_track.Id:N}&time={t0}&noctisScrobble=computer");

        Assert.Single(_lib.Scrobbles);
        Assert.Empty(_lib.Forwarded);
    }

    [Fact]
    public async Task SyncStatus_AnotherAccount_IsNotToldTheComputerSendsItsPlays()
    {
        _lib.ScrobbleServices = (true, true);
        _users.Create("bob", "another pass");
        var (signIn, _) = await SignIn(user: "bob", password: "another pass", deviceId: "phone-0002");
        var key = signIn.GetProperty("noctisSignIn").GetProperty("apiKey").GetString()!;

        var status = (await GetWithHeader("getNoctisSyncStatus", key)).GetProperty("noctisSync");

        // Its plays are never forwarded, so its phone must not offer Through Computer.
        Assert.False(status.TryGetProperty("scrobbling", out _));
    }

    [Fact]
    public async Task Scrobble_AComputerVerdictWithoutATime_IsNotForwarded_SoRepeatsCannotFloodLastFm()
    {
        var key = await SignInKey();
        var query = $"submission=true&id=tr-{_track.Id:N}&noctisScrobble=computer";

        await GetWithHeader("scrobble", key, query);
        await GetWithHeader("scrobble", key, query);
        await GetWithHeader("scrobble", key, query);

        Assert.Equal(3, _lib.Scrobbles.Count);
        Assert.Empty(_lib.Forwarded);
    }

    [Fact]
    public async Task SyncStatus_SaysWhereTheComputerSendsPlays_OnlyWhenItForwardsThem()
    {
        var key = await SignInKey();
        var before = (await GetWithHeader("getNoctisSyncStatus", key)).GetProperty("noctisSync");
        Assert.False(before.TryGetProperty("scrobbling", out _));               // a host that forwards nothing

        _lib.ScrobbleServices = (true, false);
        var s = (await GetWithHeader("getNoctisSyncStatus", key)).GetProperty("noctisSync").GetProperty("scrobbling");
        Assert.True(s.GetProperty("lastFm").GetBoolean());
        Assert.False(s.GetProperty("listenBrainz").GetBoolean());
        Assert.False(s.TryGetProperty("excluded", out _));                     // a host with no list to give

        // 12-13: the computer's "Don't scrobble" list goes with it, for a phone that sends its plays
        // itself; empty and over-long keys stay home.
        _lib.ScrobbleExcluded = new[] { "track:" + _track.Id.ToString("N"), "artist:someone", "", new string('x', 700) };
        s = (await GetWithHeader("getNoctisSyncStatus", key)).GetProperty("noctisSync").GetProperty("scrobbling");
        Assert.Equal(new[] { "track:" + _track.Id.ToString("N"), "artist:someone" },
            s.GetProperty("excluded").EnumerateArray().Select(e => e.GetString()).ToArray());
    }

    [Fact]
    public void ScrobbleTime_Bounds()
    {
        var now = new DateTime(2026, 9, 28, 12, 0, 0, DateTimeKind.Utc);
        Assert.Equal(now, NoctisServer.ScrobbleTime(null, now));
        Assert.Equal(now, NoctisServer.ScrobbleTime(long.MaxValue, now));
        Assert.Equal(now, NoctisServer.ScrobbleTime(0, now)); // 1970: before 2000
        var hourAgo = now.AddHours(-1);
        Assert.Equal(hourAgo, NoctisServer.ScrobbleTime(new DateTimeOffset(hourAgo).ToUnixTimeMilliseconds(), now));
    }

    [Fact]
    public async Task CoverArt_Size_ServesAResizedJpeg_NoSizeServesTheOriginal()
    {
        var key = await SignInKey();
        async Task<HttpResponseMessage> Cover(string query)
        {
            var req = new HttpRequestMessage(HttpMethod.Get, $"rest/getCoverArt.view?id=al-{AlbumA:N}{query}");
            req.Headers.Add(NoctisServer.KeyHeader, key);
            return await _http.SendAsync(req, TestContext.Current.CancellationToken);
        }

        foreach (var (asked, expected) in new[] { (256, 256), (300, 256), (5000, 1024), (1, 64) })
        {
            var res = await Cover($"&size={asked}");
            Assert.Equal("image/jpeg", res.Content.Headers.ContentType!.MediaType);
            using var bmp = SKBitmap.Decode(await res.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken));
            // 900×600 source: longest side = the snapped size, never upscaled past 900.
            Assert.Equal(Math.Min(expected, 900), bmp.Width);
            var height = (int)Math.Round(Math.Min(expected, 900) * 600 / 900.0);
            Assert.InRange(bmp.Height, height - 1, height + 1);
        }
        Assert.Single(Directory.GetFiles(Path.Combine(_dir, "covers"), $"{AlbumA:N}-256-*.jpg")); // cached once

        var original = await Cover("");
        Assert.Equal("image/png", original.Content.Headers.ContentType!.MediaType);

        // A cover the resizer refuses is "not found", never the (possibly huge) original.
        _resizer = (_, _, _, _) => Task.FromResult<string?>(null);
        var refused = await Cover("&size=512&f=json");
        Assert.Equal(70, ErrorCode(Envelope(await refused.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))));
    }

    private async Task<HttpResponseMessage> Avatar(string? key, string query = "")
    {
        var req = new HttpRequestMessage(HttpMethod.Get, $"rest/getAvatar.view?f=json{query}");
        if (key is not null) req.Headers.Add(NoctisServer.KeyHeader, key);
        return await _http.SendAsync(req, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task GetAvatar_ServesTheProfilePicture_ToItsOwnAccount()
    {
        var picture = Path.Combine(_dir, "avatar-20261011.png");
        var bytes = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3 };
        File.WriteAllBytes(picture, bytes);
        _lib.Avatar = picture;
        var key = await SignInKey();

        foreach (var query in new[] { "&username=alice", "&username=ALICE", "" })
        {
            var res = await Avatar(key, query);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            Assert.Equal("image/png", res.Content.Headers.ContentType!.MediaType);
            Assert.Equal(bytes, await res.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken));
            Assert.True(res.Headers.CacheControl?.NoCache); // a new pick must reach the phone at once
        }
        lock (_lib.AvatarAsks) Assert.All(_lib.AvatarAsks, name => Assert.Equal("alice", name));

        // .bmp is one of the desktop picker's types: served as a picture, not refused.
        var bmp = Path.Combine(_dir, "avatar-1.bmp");
        File.WriteAllBytes(bmp, new byte[] { 0x42, 0x4D, 1, 2 });
        _lib.Avatar = bmp;
        Assert.Equal("image/bmp", (await Avatar(key)).Content.Headers.ContentType!.MediaType);
    }

    [Fact]
    public async Task GetAvatar_NoPicture_AnotherAccount_OrNotAPicture_Is70_AndNeedsAuth()
    {
        var key = await SignInKey();
        async Task<int> Code(HttpResponseMessage res) =>
            ErrorCode(Envelope(await res.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)));

        _lib.Avatar = null;
        Assert.Equal(70, await Code(await Avatar(key, "&username=alice")));

        var picture = Path.Combine(_dir, "avatar-2.jpg");
        File.WriteAllBytes(picture, new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 });
        _lib.Avatar = picture;
        // Another account's name never gets this account's (the owner's) picture.
        Assert.Equal(70, await Code(await Avatar(key, "&username=bob")));
        // The setting can name any file: anything but a picture is refused.
        var notAPicture = Path.Combine(_dir, "notes.txt");
        File.WriteAllText(notAPicture, "secret");
        _lib.Avatar = notAPicture;
        Assert.Equal(70, await Code(await Avatar(key)));

        // Same auth as every other method: no key, no picture.
        _lib.Avatar = picture;
        var anonymous = Envelope(await (await Avatar(null)).Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal("failed", anonymous.GetProperty("status").GetString());
        var badKey = Envelope(await (await Avatar("nk_not-a-key")).Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal(40, ErrorCode(badKey));
    }

    [Fact]
    public async Task CoverResizer_RefusesOversizedSources()
    {
        var big = Path.Combine(_dir, "big.jpg");
        using (var f = File.Create(big)) f.SetLength(ServerCoverResizer.MaxSourceBytes + 1);
        var resizer = new ServerCoverResizer(Path.Combine(_dir, "covers2"));
        Assert.Null(await resizer.ResizeAsync(Guid.NewGuid(), big, 256, TestContext.Current.CancellationToken));
        var junk = Path.Combine(_dir, "junk.jpg");
        File.WriteAllBytes(junk, new byte[] { 1, 2, 3 });
        Assert.Null(await resizer.ResizeAsync(Guid.NewGuid(), junk, 256, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("::1", true)]
    [InlineData("10.1.2.3", true)]
    [InlineData("172.16.0.9", true)]
    [InlineData("172.32.0.9", false)]
    [InlineData("192.168.1.20", true)]
    [InlineData("169.254.3.4", true)]
    [InlineData("100.64.0.1", true)]     // Tailscale CGNAT
    [InlineData("100.127.255.254", true)]
    [InlineData("100.128.0.1", false)]
    [InlineData("::ffff:192.168.1.20", true)]
    [InlineData("::ffff:8.8.8.8", false)]
    [InlineData("fe80::1", true)]
    [InlineData("fd12:3456::1", true)]
    [InlineData("8.8.8.8", false)]
    [InlineData("2001:4860:4860::8888", false)]
    public void PrivateClientPolicy(string address, bool allowed)
        => Assert.Equal(allowed, ClientAddressPolicy.IsPrivate(IPAddress.Parse(address)));

    [Fact]
    public async Task AlbumPlayCounts_NearIntMax_DoNotOverflow()
    {
        _track.PlayCount = int.MaxValue;
        _lib.Tracks.Add(new Track { Id = Guid.NewGuid(), Title = "Beta", Artist = "X", AlbumArtist = "X", Album = "First", AlbumId = AlbumA, FilePath = _track.FilePath, PlayCount = int.MaxValue });
        var key = await SignInKey();
        var album = await GetWithHeader("getAlbum", key, $"id=al-{AlbumA:N}");
        Assert.Equal(2L * int.MaxValue, album.GetProperty("album").GetProperty("playCount").GetInt64());
        Assert.Equal("ok", (await GetWithHeader("getAlbumList2", key, "type=frequent")).GetProperty("status").GetString());
    }

    // ── Guest accounts (Discord 12-10, Halil: Host/Client) ──

    private const string GuestAuth = "u=bob&p=guest pass 1";

    private async Task<JsonElement> AsGuest(string method, string query = "")
    {
        var res = await _http.GetAsync($"rest/{method}.view?f=json&{GuestAuth}{(query.Length > 0 ? "&" + query : "")}", TestContext.Current.CancellationToken);
        return Envelope(await res.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    private Task<HttpResponseMessage> GuestFile(string method) =>
        _http.GetAsync($"rest/{method}.view?f=json&{GuestAuth}&id=tr-{_track.Id:N}", TestContext.Current.CancellationToken);

    [Fact]
    public async Task AGuest_BrowsesAndPlays()
    {
        _users.CreateGuest("bob", "guest pass 1");

        Assert.Equal("ok", (await AsGuest("getAlbumList2", "type=alphabeticalByName")).GetProperty("status").GetString());
        Assert.Equal("ok", (await AsGuest("getAlbum", $"id=al-{AlbumA:N}")).GetProperty("status").GetString());
        Assert.Equal("ok", (await AsGuest("search3", "query=Alpha")).GetProperty("status").GetString());
        Assert.Equal("ok", (await AsGuest("getPlaylists")).GetProperty("status").GetString());

        var audio = await GuestFile("stream");
        Assert.Equal(HttpStatusCode.OK, audio.StatusCode);
        Assert.Equal(3000, (await audio.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken)).Length);
        var cover = await _http.GetAsync($"rest/getCoverArt.view?{GuestAuth}&id=al-{AlbumA:N}", TestContext.Current.CancellationToken);
        Assert.Equal("image/png", cover.Content.Headers.ContentType?.MediaType);

        var user = (await AsGuest("getUser")).GetProperty("user");
        Assert.False(user.GetProperty("adminRole").GetBoolean());
        Assert.False(user.GetProperty("playlistRole").GetBoolean());
        Assert.False(user.GetProperty("downloadRole").GetBoolean());
        Assert.False(user.GetProperty("scrobblingEnabled").GetBoolean());
        Assert.True(user.GetProperty("streamRole").GetBoolean());
    }

    [Theory]
    [InlineData("star", "id=tr-00000000000000000000000000000001")]
    [InlineData("unstar", "id=tr-00000000000000000000000000000001")]
    [InlineData("createPlaylist", "name=Mine")]
    [InlineData("updatePlaylist", "playlistId=pl-00000000000000000000000000000001&name=Theirs")]
    [InlineData("deletePlaylist", "id=pl-00000000000000000000000000000001")]
    [InlineData("noctisSignIn", "deviceId=phone-0002&deviceName=Phone")]
    [InlineData("noctisUploadTrack", "")]
    [InlineData("noctisHasTracks", "")]
    [InlineData("getNoctisSyncStatus", "")]
    [InlineData("pushNoctisSyncChanges", "")]
    [InlineData("noctisPlays", "")]
    [InlineData("getNoctisRemote", "")]
    [InlineData("noctisRemoteControl", "action=pause")]
    [InlineData("getAvatar", "")]
    [InlineData("aMethodAddedLater", "")]      // refused until it is named in the guest list
    public async Task AGuest_ChangesNothing_AndReachesNothingElse(string method, string query)
    {
        _users.CreateGuest("bob", "guest pass 1", canDownload: true);

        var r = await AsGuest(method, query);

        Assert.Equal("failed", r.GetProperty("status").GetString());
        Assert.Equal(SubsonicResponse.ErrNotAuthorized, ErrorCode(r));
        Assert.Equal(0, _lib.Writes);
        Assert.Empty(_users.Devices());
    }

    [Fact]
    public async Task AGuestsPlayerCalls_AreAnswered_AndDropped()
    {
        _users.CreateGuest("bob", "guest pass 1");

        Assert.Equal("ok", (await AsGuest("scrobble", $"id=tr-{_track.Id:N}&submission=true")).GetProperty("status").GetString());
        Assert.Equal("ok", (await AsGuest("savePlayQueue", $"id=tr-{_track.Id:N}&current=tr-{_track.Id:N}")).GetProperty("status").GetString());
        Assert.Equal("ok", (await AsGuest("getPlayQueue")).GetProperty("status").GetString());

        Assert.Empty(_lib.Scrobbles);
        Assert.Equal(0, _lib.QueueSaves);
    }

    [Fact]
    public async Task AGuest_DownloadsOnlyWhenTheOwnerAllowsIt()
    {
        _users.CreateGuest("bob", "guest pass 1");

        var refused = await GuestFile("download");
        Assert.Equal(SubsonicResponse.ErrNotAuthorized, ErrorCode(Envelope(await refused.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))));

        Assert.True(_users.SetGuestDownloads("bob", true));
        var allowed = await GuestFile("download");
        Assert.Equal(3000, (await allowed.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken)).Length);
        Assert.True((await AsGuest("getUser")).GetProperty("user").GetProperty("downloadRole").GetBoolean());

        // The switch is a guest's only: the owner's account always downloads, and is never changed here.
        Assert.False(_users.SetGuestDownloads("alice", false));
        Assert.True(_users.List().Single(u => u.Name == "alice").CanDownload);
    }

    [Fact]
    public async Task AGuest_IsNotShownTheOwnersFavourites()
    {
        _users.CreateGuest("bob", "guest pass 1");
        _track.IsFavorite = true;
        var key = await SignInKey();

        Assert.Equal(1, (await GetWithHeader("getStarred2", key)).GetProperty("starred2").GetProperty("song").GetArrayLength());
        Assert.Equal(0, (await AsGuest("getStarred2")).GetProperty("starred2").GetProperty("song").GetArrayLength());
    }

    [Fact]
    public async Task RemovingAGuest_StopsThemAtOnce()
    {
        _users.CreateGuest("bob", "guest pass 1");
        Assert.Equal("ok", (await AsGuest("getArtists")).GetProperty("status").GetString());

        Assert.True(_users.Delete("bob"));

        Assert.Equal(SubsonicResponse.ErrWrongCredentials, ErrorCode(await AsGuest("getArtists")));
    }

    [Fact]
    public void AGuest_IsNeverTheMainAccount()
    {
        _users.CreateGuest("aaron", "guest pass 1");   // sorts before the owner
        _lib.ProfileName = "heartached";

        Assert.Equal("alice", NoctisServer.MainAccount(_users.List())!.Name);
        Assert.Equal("alice", _server.ResolveSignInName("heartached"));

        // The owner's account removed, the guest left: still no main account.
        _users.Delete("alice");
        Assert.Null(NoctisServer.MainAccount(_users.List()));
        Assert.Equal("heartached", _server.ResolveSignInName("heartached"));
    }

    [Fact]
    public void GuestAccounts_KeepTheOwnersRules_AndAnOlderDatabaseOpens()
    {
        Assert.Equal(ServerUserProblem.NameMissing, Assert.Throws<ServerUserException>(() => _users.CreateGuest("", "guest pass 1")).Problem);
        Assert.Equal(ServerUserProblem.PasswordTooShort, Assert.Throws<ServerUserException>(() => _users.CreateGuest("bob", "short")).Problem);
        _users.CreateGuest("bob", "guest pass 1");
        Assert.Equal(ServerUserProblem.NameTaken, Assert.Throws<ServerUserException>(() => _users.CreateGuest("BOB", "guest pass 2")).Problem);
        var bob = _users.List().Single(u => u.Name == "bob");
        Assert.True(bob.IsGuest);
        Assert.False(bob.IsAdmin);
        Assert.False(bob.CanDownload);
        Assert.True(_users.Verify("bob", "guest pass 1")!.IsGuest);
        Assert.False(_users.List().Single(u => u.Name == "alice").IsGuest);

        // A users.db from before guests: its accounts open as what they were.
        var old = Path.Combine(_dir, "old.db");
        using (var con = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={old}"))
        {
            con.Open();
            using var cmd = con.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE users (name TEXT PRIMARY KEY COLLATE NOCASE, salt BLOB NOT NULL, hash BLOB NOT NULL,
                    iterations INTEGER NOT NULL, is_admin INTEGER NOT NULL DEFAULT 0, api_key_hash TEXT, created_utc TEXT NOT NULL);
                INSERT INTO users (name, salt, hash, iterations, is_admin, created_utc) VALUES ('owner', x'00', x'00', 1, 1, '2026-11-01T00:00:00.0000000Z');
                """;
            cmd.ExecuteNonQuery();
        }
        var store = new ServerUserStore(old);
        var owner = Assert.Single(store.List());
        Assert.True(owner is { Name: "owner", IsAdmin: true, IsGuest: false, CanDownload: true });
        store.CreateGuest("friend", "guest pass 1", canDownload: true);
        Assert.True(store.List().Single(u => u.Name == "friend") is { IsGuest: true, CanDownload: true });
    }

    private sealed class FakeLibrary : IServerLibrary
    {
        public List<Track> Tracks { get; }
        private readonly Album _album;
        private readonly string _cover;
        public List<(Guid Id, DateTime Played)> Scrobbles { get; } = new();

        public FakeLibrary(Track track, Guid albumId, string cover)
        {
            Tracks = new List<Track> { track };
            _album = new Album { Id = albumId, Name = "First", Artist = "X", TrackCount = 1 };
            _cover = cover;
        }

        public Task<LibrarySnapshot> SnapshotAsync() => Task.FromResult(new LibrarySnapshot(Tracks.ToList(), new List<Album> { _album }, new List<Artist> { new() { Id = Guid.NewGuid(), Name = "X" } }, new List<Playlist>()));
        public string? ArtworkPath(Guid albumId) => albumId == _album.Id ? _cover : null;
        public string? ProfileName { get; set; }
        /// <summary>The desktop's profile picture; null = none.</summary>
        public string? Avatar { get; set; }
        public List<string> AvatarAsks { get; } = new();
        public string? AvatarPath(string userName) { lock (AvatarAsks) AvatarAsks.Add(userName); return Avatar; }
        /// <summary>Calls that would change the library (star, playlists).</summary>
        public int Writes;
        public int QueueSaves;
        public Task SavePlayQueueAsync(PhoneHandoff handoff) { Interlocked.Increment(ref QueueSaves); return Task.CompletedTask; }
        public Task SetStarredAsync(IReadOnlyList<Guid> trackIds, IReadOnlyList<Guid> albumIds, IReadOnlyList<Guid> artistIds, bool starred)
        {
            Interlocked.Increment(ref Writes);
            return Task.CompletedTask;
        }
        public Task ScrobbleAsync(Guid trackId) => ScrobbleAsync(trackId, DateTime.UtcNow);
        public Task ScrobbleAsync(Guid trackId, DateTime playedUtc) { lock (Scrobbles) Scrobbles.Add((trackId, playedUtc)); return Task.CompletedTask; }
        /// <summary>The plays sent on to the desktop's Last.fm / ListenBrainz.</summary>
        public List<(Guid Id, DateTime Played)> Forwarded { get; } = new();
        public Task ScrobbleAsync(Guid trackId, DateTime playedUtc, bool forward)
        {
            if (forward) lock (Scrobbles) Forwarded.Add((trackId, playedUtc));
            return ScrobbleAsync(trackId, playedUtc);
        }
        /// <summary>The device each play was logged as (its id and name).</summary>
        public List<(string? Device, string? Name)> ScrobbleDevices { get; } = new();
        public Task ScrobbleAsync(Guid trackId, DateTime playedUtc, bool forward, string? device, string? deviceName)
        {
            lock (Scrobbles) ScrobbleDevices.Add((device, deviceName));
            return ScrobbleAsync(trackId, playedUtc, forward);
        }
        public (bool LastFm, bool ListenBrainz)? ScrobbleServices { get; set; }
        public string[]? ScrobbleExcluded { get; set; }
        public Task<IReadOnlyList<string>?> ScrobbleExcludedKeysAsync() => Task.FromResult<IReadOnlyList<string>?>(ScrobbleExcluded);
        public Task<Playlist> CreatePlaylistAsync(string name, IReadOnlyList<Guid> trackIds)
        {
            Interlocked.Increment(ref Writes);
            return Task.FromResult(new Playlist { Name = name });
        }
        public Task<bool> UpdatePlaylistAsync(Guid id, string? name, IReadOnlyList<Guid> add, IReadOnlyList<int> removeIndexes) => Task.FromResult(false);
        public Task<bool> DeletePlaylistAsync(Guid id) => Task.FromResult(false);
        public Task ApplyTrackStateAsync(Guid trackId, Noctis.Services.Sync.TrackSyncState state) => Task.CompletedTask;
        public Task ApplyPlaylistStateAsync(Guid playlistId, Noctis.Services.Sync.PlaylistSyncState state) => Task.CompletedTask;
    }
}

using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography.X509Certificates;
using Noctis.Mobile.Services.Account;
using Noctis.Models;
using Noctis.Services;
using Noctis.Services.Server;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Owner 12-12 ("yes do these"), from Halil's 5G post on Discord: the computer's optional
/// public address. An owner who runs an https reverse proxy in front of Noctis types its
/// address in Settings; the pairing QR code carries it; a phone that is not at home signs in
/// and plays through it, trusting the proxy's certificate the way a browser does. Every home
/// address keeps the pin and nothing but the pin.
/// </summary>
public class PublicAddress1212Tests : IAsyncLifetime
{
    private const string Fp = "AB:CD:EF:01:23:45:67:89:AB:CD:EF:01:23:45:67:89:AB:CD:EF:01:23:45:67:89:AB:CD:EF:01:23:45:67:89";
    private const string Secret = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJ0123-_Q";
    private const string PublicHost = "music.example.com";
    private const string HomeAddress = "192.168.77.77";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "NoctisTests", "public-addr-" + Guid.NewGuid().ToString("N"));
    private ServerUserStore _users = null!;

    public ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        _users = new ServerUserStore(Path.Combine(_dir, "users.db"));
        _users.Create("alice", "correct horse", isAdmin: true);
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch { }
        return ValueTask.CompletedTask;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ── The address ──

    [Theory]
    [InlineData("music.example.com", "https://music.example.com")]
    [InlineData(" https://Music.Example.com/ ", "https://music.example.com")]
    [InlineData("https://music.example.com:443", "https://music.example.com")]
    [InlineData("music.example.com:8443", "https://music.example.com:8443")]
    [InlineData("my-home.duckdns.org", "https://my-home.duckdns.org")]
    public void APublicAddress_IsAnHttpsDomainName_WithAnOptionalPort(string typed, string expected)
    {
        Assert.True(PublicServerAddress.TryNormalize(typed, out var url));
        Assert.Equal(expected, url);
    }

    [Theory]
    [InlineData("")]
    [InlineData("http://music.example.com")]         // https only
    [InlineData("203.0.113.7")]                      // an IP has no name a certificate could vouch for
    [InlineData("https://192.168.1.20:4747")]
    [InlineData("[2001:db8::1]")]
    [InlineData("studio-pc")]                        // home-network names
    [InlineData("studio-pc.local")]
    [InlineData("nas.lan")]
    [InlineData("music.example.com/noctis")]         // no path, query or user name
    [InlineData("music.example.com?x=1")]
    [InlineData("user@music.example.com")]
    [InlineData("music.example.com:0")]
    [InlineData("music.example.com:70000")]
    [InlineData("music..example.com")]
    [InlineData("-music.example.com")]
    [InlineData("music.example.123")]
    [InlineData("mu sic.example.com")]
    public void AnythingElse_IsNotAPublicAddress(string typed)
        => Assert.False(PublicServerAddress.TryNormalize(typed, out _));

    // ── The QR code ──

    [Fact]
    public void TheCode_CarriesThePublicAddress_Last_AndIsTheOldCodeWithoutOne()
    {
        var plain = PairingPayload.Build(new[] { "192.168.1.20" }, 4747, Fp, Secret);
        Assert.EndsWith("&s=" + Secret, plain);
        Assert.True(PairingPayload.TryParse(plain, out var old));
        Assert.Null(old!.PublicUrl);

        var text = PairingPayload.Build(new[] { "192.168.1.20" }, 4747, Fp, Secret, " HTTPS://Music.Example.com/ ");
        Assert.Equal(plain + "&u=music.example.com", text);
        Assert.True(PairingPayload.TryParse(text, out var p));
        Assert.Equal("https://music.example.com", p!.PublicUrl);
        Assert.Equal(new[] { "https://192.168.1.20:4747" }, p.ServerUrls);
        Assert.DoesNotContain(Secret, p.ToString());

        Assert.True(PairingPayload.TryParse(PairingPayload.Build(new[] { "10.0.0.5" }, 4747, Fp, Secret, "music.example.com:8443"), out var ported));
        Assert.Equal("https://music.example.com:8443", ported!.PublicUrl);
        Assert.Throws<ArgumentException>(() => PairingPayload.Build(new[] { "192.168.1.20" }, 4747, Fp, Secret, "203.0.113.7"));
    }

    [Theory]
    [InlineData("&u=203.0.113.7")]                   // not a name
    [InlineData("&u=https://music.example.com")]     // not as the code writes it
    [InlineData("&u=Music.Example.com")]
    [InlineData("&u=music.example.com:443")]
    [InlineData("&u=music.example.com/")]
    [InlineData("&u=studio-pc.local")]
    [InlineData("&u=")]
    [InlineData("&x=music.example.com")]             // another field
    [InlineData("&u=music.example.com&u=other.example.com")]
    public void AScannedCode_WithAnyOtherFifthField_IsRefusedWhole(string tail)
    {
        var plain = PairingPayload.Build(new[] { "192.168.1.20" }, 4747, Fp, Secret);
        Assert.False(PairingPayload.TryParse(plain + tail, out var p));
        Assert.Null(p);
    }

    // ── The setting's box ──

    [Fact]
    public void TheBox_SitsInThePhoneCardsAdvancedPart_WithItsHintAndItsError()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "src", "Noctis"))) dir = dir.Parent;
        var doc = System.Xml.Linq.XDocument.Load(Path.Combine(dir!.FullName, "src", "Noctis", "Views", "SettingsView.axaml"));
        System.Xml.Linq.XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        System.Xml.Linq.XElement Named(string name) => doc.Descendants().Single(e => (string?)e.Attribute(x + "Name") == name);

        var box = Named("PublicAddressBox");
        Assert.Equal("{Binding NoctisServerPublicAddress}", (string?)box.Attribute("Text"));
        Assert.Equal("{loc:T Phone.PublicAddress}", (string?)box.Attribute("AutomationProperties.Name"));
        var advanced = Named("PhoneAdvancedBody");
        Assert.Contains(advanced.Descendants(), e => e == box);
        Assert.Contains(advanced.Descendants(), e => (string?)e.Attribute("Text") == "{loc:T Phone.PublicAddressDesc}");
        Assert.Equal("{Binding NoctisServerPublicAddressError}", (string?)Named("PublicAddressErrorText").Attribute("Text"));
    }

    // ── The phone ──

    /// <summary>A phone's network for the tests: <see cref="PublicHost"/> leads to the test
    /// server on loopback (the proxy), <see cref="HomeAddress"/> is reachable or not, and the
    /// platform trusts the certificate for the hosts in <paramref name="trustedHosts"/>.</summary>
    private sealed class Network(int port)
    {
        public HashSet<string> TrustedHosts { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool AtHome { get; set; }
        public List<string> Connections { get; } = new();

        public HttpMessageHandler Handler(NoctisCertificateCheck accept) => new SocketsHttpHandler
        {
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (sender, cert, _, _) =>
                    cert != null && accept(X509CertificateLoader.LoadCertificate(cert.GetRawCertData()),
                        TrustedHosts.Contains(((SslStream)sender).TargetHostName)),
            },
            ConnectCallback = async (context, ct) =>
            {
                var host = context.DnsEndPoint.Host;
                lock (Connections) Connections.Add(host);
                var reachable = host == PublicHost || host == "127.0.0.1" || (host == HomeAddress && AtHome);
                if (!reachable) throw new SocketException((int)SocketError.HostUnreachable);
                var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(IPAddress.Loopback, port, ct);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            },
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.Zero,
        };
    }

    private NoctisAccountService Phone(Network network, string name = "phone")
    {
        var persistence = new PersistenceService(Path.Combine(_dir, name + "-files"));
        var library = new LibraryService(new MetadataService(), persistence, new SqliteLibraryIndexService(persistence),
            new NoctisAccountLibraryTests.NoOpAudit());
        return new NoctisAccountService(library, persistence, network.Handler,
            Path.Combine(_dir, name + "-nobackup", "account"), Path.Combine(_dir, name + "-nobackup", "offline"), "Test Phone", marshal: a => a());
    }

    private async Task<(NoctisServer Server, X509Certificate2 Certificate)> StartAsync()
    {
        var cert = ServerCertificate.LoadOrCreate(Path.Combine(_dir, "tls"));
        var server = new NoctisServer(new LyricsDesk(new List<Track>()), _users, "test") { PrivateClientsOnly = true };
        await server.StartAsync(0, cert, Ct, IPAddress.Loopback);
        return (server, cert);
    }

    [Fact]
    public async Task AwayFromHome_ThePhoneSignsInThroughThePublicAddress_ByItsWebCertificate()
    {
        // Schannel refuses ephemeral private keys for a server credential (see NoctisServerTests).
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS()) return; // macOS: verified to pass there (12-14)
        var (server, proxyCert) = await StartAsync();
        await using var serverScope = server;
        using var computersOwn = ServerCertificate.Create();   // what the QR pins; the proxy shows another
        var network = new Network(server.Port);
        var publicUrl = $"https://{PublicHost}:{server.Port}";
        var svc = Phone(network);

        // A proxy whose certificate nothing vouches for: nothing is sent, the code stays good.
        var secret = server.IssuePairingCode("alice", out _);
        Assert.True(PairingPayload.TryParse(PairingPayload.Build(new[] { HomeAddress }, 4747, ServerCertificate.Fingerprint(computersOwn), secret, publicUrl), out var code));
        var refused = await Assert.ThrowsAsync<NoctisServerException>(() => svc.SignInWithPairingAsync(code!, Ct));
        Assert.Equal(NoctisErrorKind.CertificateChanged, refused.Kind);
        Assert.True(server.HasLivePairingCode);
        Assert.False(svc.IsSignedIn);
        Assert.Equal(new[] { HomeAddress, PublicHost }, network.Connections);   // home first, then the public address

        // The platform trusts it for that name (a certificate from a public authority): signed in there.
        network.TrustedHosts.Add(PublicHost);
        await svc.SignInWithPairingAsync(code!, Ct);
        Assert.True(svc.IsSignedIn);
        var account = svc.Account!;
        Assert.Equal(publicUrl, account.ServerUrl);
        Assert.Equal(publicUrl, account.PublicUrl);
        Assert.True(account.IsPublic(account.ServerUrl));
        Assert.Equal(new[] { $"https://{HomeAddress}:4747" }, account.OtherServerUrls);
        Assert.Equal(ServerCertificate.Fingerprint(computersOwn), account.Fingerprint);   // the pin is still the computer's
        Assert.NotEqual(ServerCertificate.Fingerprint(proxyCert), account.Fingerprint);
        Assert.Single(_users.Devices());

        // Started again (the account read back from disk): it still talks through the public
        // address, and a renewed proxy certificate would pass the same way.
        var again = Phone(network);
        Assert.Equal(publicUrl, again.Account!.PublicUrl);
        await again.SignOutAsync(removeDownloads: false, Ct);
        Assert.Empty(_users.Devices());
    }

    [Fact]
    public async Task AtHome_ThePhoneSignsInByThePin_KeepsThePublicAddress_AndMovesToItWhenHomeStopsAnswering()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS()) return; // macOS: verified to pass there (12-14)
        var (server, cert) = await StartAsync();
        await using var serverScope = server;
        var network = new Network(server.Port) { AtHome = true };
        network.TrustedHosts.Add(PublicHost);
        var publicUrl = $"https://{PublicHost}:{server.Port}";
        var homeUrl = $"https://{HomeAddress}:{server.Port}";
        var svc = Phone(network);

        var secret = server.IssuePairingCode("alice", out _);
        Assert.True(PairingPayload.TryParse(PairingPayload.Build(new[] { HomeAddress }, server.Port, ServerCertificate.Fingerprint(cert), secret, publicUrl), out var code));
        await svc.SignInWithPairingAsync(code!, Ct);

        var account = svc.Account!;
        Assert.Equal(homeUrl, account.ServerUrl);
        Assert.False(account.IsPublic(account.ServerUrl));
        Assert.Equal(publicUrl, account.PublicUrl);
        Assert.Equal(new[] { publicUrl }, account.OtherServerUrls);
        // The public address was not needed (the sync that follows a sign-in goes home too).
        lock (network.Connections) Assert.All(network.Connections, host => Assert.Equal(HomeAddress, host));

        // Out of the house: the home address stops answering, the public one takes over.
        network.AtHome = false;
        var move = typeof(NoctisAccountService).GetMethod("TryOtherAddressAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Assert.True(await (Task<bool>)move.Invoke(svc, [Ct])!);
        Assert.Equal(publicUrl, svc.Account!.ServerUrl);
        Assert.Equal(new[] { homeUrl }, svc.Account.OtherServerUrls);
        Assert.Equal(publicUrl, svc.Account.PublicUrl);
    }

    [Fact]
    public async Task AHomeAddress_IsNeverTrustedByAWebCertificate_OnlyByThePin()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS()) return; // macOS: verified to pass there (12-14)
        var (server, cert) = await StartAsync();
        await using var serverScope = server;
        using var other = ServerCertificate.Create();
        var network = new Network(server.Port) { AtHome = true };
        // Even a platform that says "trusted" for the home address and loopback.
        network.TrustedHosts.Add(HomeAddress);
        network.TrustedHosts.Add("127.0.0.1");
        var wrongPin = ServerCertificate.Fingerprint(other);
        var rightPin = ServerCertificate.Fingerprint(cert);

        // Signing in with a code that pins another certificate: refused, as before.
        var svc = Phone(network);
        var secret = server.IssuePairingCode("alice", out _);
        Assert.True(PairingPayload.TryParse(PairingPayload.Build(new[] { HomeAddress }, server.Port, wrongPin, secret), out var forged));
        var ex = await Assert.ThrowsAsync<NoctisServerException>(() => svc.SignInWithPairingAsync(forged!, Ct));
        Assert.Equal(NoctisErrorKind.CertificateChanged, ex.Kind);
        Assert.True(server.HasLivePairingCode);

        // The client itself: web trust is only ever given to the address it is asked for.
        using (var pinned = new NoctisServerClient(network.Handler, $"https://127.0.0.1:{server.Port}", wrongPin, deviceKey: null))
            Assert.Equal(NoctisErrorKind.CertificateChanged,
                (await Assert.ThrowsAsync<NoctisServerException>(() => pinned.PairSignInAsync("x", "device-0001", "Phone", Ct))).Kind);
        using (var right = new NoctisServerClient(network.Handler, $"https://127.0.0.1:{server.Port}", rightPin, deviceKey: null))
            Assert.Equal(NoctisErrorKind.PairingExpired,   // reached the server: only the made-up code is wrong
                (await Assert.ThrowsAsync<NoctisServerException>(() => right.PairSignInAsync(new string('a', 43), "device-0001", "Phone", Ct))).Kind);

        // A first look: trusted for the name only counts at a public name.
        Assert.False((await svc.ProbeAsync($"https://127.0.0.1:{server.Port}", Ct)).WebTrusted);
        network.TrustedHosts.Add(PublicHost);
        var probe = await svc.ProbeAsync($"https://{PublicHost}:{server.Port}", Ct);
        Assert.True(probe.WebTrusted);
        Assert.Equal(rightPin, probe.Fingerprint);
    }

    [Fact]
    public async Task TypedAtSignIn_APublicAddressTheWebVouchesFor_SignsIn_AndIsKeptAsThePublicAddress()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS()) return; // macOS: verified to pass there (12-14)
        var (server, cert) = await StartAsync();
        await using var serverScope = server;
        var network = new Network(server.Port);
        network.TrustedHosts.Add(PublicHost);
        var publicUrl = $"https://{PublicHost}:{server.Port}";
        var svc = Phone(network);

        var probe = await svc.ProbeAsync(publicUrl, Ct);
        Assert.True(probe.WebTrusted);
        await svc.SignInAtPublicAddressAsync(publicUrl, "alice", "correct horse", probe.Fingerprint, Ct);

        Assert.True(svc.IsSignedIn);
        Assert.Equal(publicUrl, svc.Account!.ServerUrl);
        Assert.Equal(publicUrl, svc.Account.PublicUrl);

        // Not for an address that is not a public name, whatever the caller says.
        var other = Phone(network, "phone2");
        var refused = await Assert.ThrowsAsync<NoctisServerException>(() =>
            other.SignInAtPublicAddressAsync($"https://127.0.0.1:{server.Port}", "alice", "correct horse", ServerCertificate.Fingerprint(cert), Ct));
        Assert.Equal(NoctisErrorKind.InvalidAddress, refused.Kind);
        Assert.False(other.IsSignedIn);
    }
}

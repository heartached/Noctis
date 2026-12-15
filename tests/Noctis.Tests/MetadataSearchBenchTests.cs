using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Noctis.Models;
using Noctis.Services.MetadataSearch;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Find Metadata accuracy bench (owner 11-30: "a lot of things aren't being fetched/searched
/// correctly, specially from apple music … only the correct track title and artist should be
/// searched"). 27 real songs (two added 12-05), each with the tags a file of that release carries, run through
/// the real engine (all three providers) against responses recorded from the live APIs
/// (Fixtures/MetadataSearchBench). Per case: is the file's own release ranked first, how many
/// rows name another song or another artist, and which fields the top row fills.
///
/// Modes (environment):
///   default                   replay only (offline); a request without a recording fails the test
///   NOCTIS_MSBENCH_RECORD=1   replay, and fetch + record what is missing (real pacers, polite)
///   NOCTIS_MSBENCH_LIVE=1     no recordings: the live services, timed cold and warm
///   NOCTIS_MSBENCH_OUT=file   also write the table there
/// </summary>
public class MetadataSearchBenchTests
{
    private readonly ITestOutputHelper _out;
    public MetadataSearchBenchTests(ITestOutputHelper output) => _out = output;

    private static string Dir => Path.Combine(AppContext.BaseDirectory, "Fixtures", "MetadataSearchBench");

    /// <summary>Recordings are written back to the source tree so they can be committed.</summary>
    private static string SourceDir
    {
        get
        {
            var d = new DirectoryInfo(AppContext.BaseDirectory);
            while (d != null && !File.Exists(Path.Combine(d.FullName, "Noctis.Tests.csproj"))) d = d.Parent;
            return d == null ? Dir : Path.Combine(d.FullName, "Fixtures", "MetadataSearchBench");
        }
    }

    internal sealed record BenchCase
    {
        public string Id { get; init; } = "";
        public string Title { get; init; } = "";
        public string Artist { get; init; } = "";
        public string Album { get; init; } = "";
        public string? AlbumArtist { get; init; }
        public string[]? Expect { get; init; }
        public string? ExpectTitleOnly { get; init; }
        public string[]? TitleAliases { get; init; }
        public string[]? ArtistAliases { get; init; }
        public string? Note { get; init; }
        public int? Dur { get; init; }
        public int? Tn { get; init; }
        public int? Tc { get; init; }
        public int? Dn { get; init; }
        public int? Year { get; init; }
        public string? Isrc { get; init; }
        public string? Upc { get; init; }

        public MetadataQuery ToQuery() => new()
        {
            Title = Title,
            Artist = Artist,
            Album = Album,
            AlbumArtist = AlbumArtist ?? Artist,
            Duration = Dur is > 0 ? TimeSpan.FromSeconds(Dur.Value) : null,
            TrackNumber = Tn,
            TrackCount = Tc,
            DiscNumber = Dn,
            Year = Year,
            Isrc = Isrc ?? string.Empty,
            Barcode = Upc ?? string.Empty,
        };
    }

    internal static IReadOnlyList<BenchCase> Cases()
        => JsonSerializer.Deserialize<List<BenchCase>>(File.ReadAllText(Path.Combine(Dir, "cases.json"), Encoding.UTF8),
               new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

    // ── Ground truth (deliberately independent of the engine's own matching) ──

    private static string Fold(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        var d = s.Replace("&", " and ").Normalize(NormalizationForm.FormKD);
        var sb = new StringBuilder();
        foreach (var ch in d)
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark && char.IsLetterOrDigit(ch))
                sb.Append(char.ToLowerInvariant(ch));
        return sb.ToString();
    }

    /// <summary>The song's name without bracketed or " - " suffixes (versions, feat., remasters).</summary>
    private static string BaseTitle(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        // Balanced, as MatchText reads brackets (12-13): "紅蓮華 (COCKTAiL PARTY [SWEET] Live Version)"
        // is 紅蓮華 live, not "紅蓮華 Live Version)".
        var t = System.Text.RegularExpressions.Regex.Replace(s, @"[\(\[（［【](?>[^\(\[（［【\)\]）］】]+|[\(\[（［【](?<d>)|[\)\]）］】](?<-d>))*(?(d)(?!))[\)\]）］】]", " ");
        var dash = t.IndexOf(" - ", StringComparison.Ordinal);
        if (dash > 0) t = t[..dash];
        // Japanese releases wrap the version in dashes or wave dashes: "Gurenge -TV version-".
        t = System.Text.RegularExpressions.Regex.Replace(t, @"(?:\s+-[^-]+-|\s*[~～〜][^~～〜]+[~～〜])\s*$", "");
        return Fold(t);
    }

    private static IEnumerable<string> Names(string? artist)
        => System.Text.RegularExpressions.Regex.Split(artist ?? "", @"\s*(?:,|&|/|;|\+|\bfeat\.?|\bft\.?|\bfeaturing\b|\bwith\b|\band\b|\bx\b)\s*",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase)
            .Select(Fold).Where(n => n.Length > 0);

    internal static bool TitleRight(BenchCase c, MetadataCandidate r)
    {
        var want = c.ExpectTitleOnly ?? c.Title;
        var got = BaseTitle(r.Title);
        if (got.Length == 0) return false;
        if (got == BaseTitle(want)) return true;
        // Classical movement titles: "Suite bergamasque, L. 75: III. Clair de lune".
        var movement = r.Title.Contains(':') ? BaseTitle(r.Title[(r.Title.LastIndexOf(':') + 1)..]) : "";
        var bare = System.Text.RegularExpressions.Regex.Replace(movement, "^(?:[ivx]+|no\\d+|\\d+)", "");
        if (bare.Length > 0 && (bare.StartsWith(BaseTitle(want), StringComparison.Ordinal) || movement == BaseTitle(want))) return true;
        return (c.TitleAliases ?? Array.Empty<string>()).Any(a => BaseTitle(a) == got);
    }

    internal static bool ArtistRight(BenchCase c, MetadataCandidate r)
    {
        var want = Names(c.Artist).Concat((c.ArtistAliases ?? Array.Empty<string>()).Select(Fold)).ToList();
        if (want.Count == 0) return true;
        // Credited artists include the ones the title features: "Home (with Michael Bublé)".
        var featured = System.Text.RegularExpressions.Regex.Matches(r.Title,
                @"(?:[\(\[]\s*(?:feat\.?|ft\.?|featuring|with)\s+([^\)\]]+)[\)\]])|(?:\s(?:feat\.?|ft\.?|featuring)\s+(.+)$)",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase)
            .SelectMany(m => Names(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value));
        var got = Names(r.Artist).Concat(featured).ToList();
        var whole = Fold(r.Artist);
        // Names compared whole: "Killer Queen" (a tribute act) is not "Queen", "The XX's" not "The xx".
        return want.Any(w => got.Contains(w) || whole == w);
    }

    internal static bool RowRight(BenchCase c, MetadataCandidate r) => TitleRight(c, r) && ArtistRight(c, r);

    internal static bool ReleaseRight(BenchCase c, MetadataCandidate r)
    {
        if (!RowRight(c, r)) return false;
        if (c.Expect is not { Length: > 0 }) return true;
        var album = Fold(r.Album);
        return c.Expect.Any(e => Fold(e) == album);
    }

    private static readonly (string Name, Func<MetadataCandidate, bool> Has)[] FieldChecks =
    {
        ("cover", r => r.ArtworkUrl != null),
        ("album", r => r.Album.Length > 0),
        ("albumArtist", r => r.AlbumArtist.Length > 0),
        ("year", r => r.Year is > 0),
        ("date", r => r.ReleaseDate.Length >= 10),
        ("track#", r => r.TrackNumber is > 0),
        ("tracks", r => r.TrackCount is > 0),
        ("disc#", r => r.DiscNumber is > 0),
        ("discs", r => r.DiscCount is > 0),
        ("genre", r => r.Genre.Length > 0),
        ("label", r => r.Label.Length > 0),
        ("copyright", r => r.Copyright.Length > 0),
        ("upc", r => r.Barcode.Length > 0),
        ("isrc", r => r.Isrc.Length > 0),
        ("composer", r => r.Composer.Length > 0),
        ("explicit", r => r.Explicit != null),
    };

    // ── The bench ──

    [Fact]
    public async Task Bench_TestSet_RanksTheFilesReleaseFirst_AndListsOnlyThatSong()
    {
        var live = Environment.GetEnvironmentVariable("NOCTIS_MSBENCH_LIVE") == "1";
        var record = Environment.GetEnvironmentVariable("NOCTIS_MSBENCH_RECORD") == "1";
        var handler = new FixtureHandler(SourceDir, Dir, live ? FixtureMode.Live : record ? FixtureMode.Record : FixtureMode.Replay);
        var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
        var polite = live || record;
        var timing = new TimingProviders(polite
            ? MetadataSearchService.DefaultProviders(http)
            : new IMetadataProvider[]
            {
                new DeezerProvider(http, null, new RequestPacer(TimeSpan.Zero)),
                new AppleMusicProvider(http, null, new RequestPacer(TimeSpan.Zero)),
                new MusicBrainzProvider(http, null, new RequestPacer(TimeSpan.Zero)),
            });
        IMetadataSearchService svc = new MetadataSearchService(http, () => new AppSettings(), timing.Providers);

        var report = new StringBuilder();
        var rows = new StringBuilder();
        int rightFirst = 0, wrongRows = 0, totalRows = 0, fieldsFilled = 0, cases = 0, rightRows = 0;
        var timings = new List<string>();
        // NOCTIS_MSBENCH_ONLY=id,id: a subset (a live run of all 25 would itself exceed Apple's
        // ~20 requests a minute and measure the pacer, not a search).
        var only = Environment.GetEnvironmentVariable("NOCTIS_MSBENCH_ONLY")?.Split(',', StringSplitOptions.RemoveEmptyEntries);
        foreach (var c in Cases().Where(c => only is not { Length: > 0 } || only.Contains(c.Id)))
        {
            cases++;
            var q = c.ToQuery();
            handler.ResetCounters();
            timing.Reset();
            var sw = Stopwatch.StartNew();
            var first = TimeSpan.Zero;
            var progress = new SyncProgress(_ => { if (first == TimeSpan.Zero) first = sw.Elapsed; });
            var result = await svc.SearchAsync(q, progress, TestContext.Current.CancellationToken);
            var cold = sw.Elapsed;
            if (first == TimeSpan.Zero) first = cold;
            var (reqCold, bytesCold) = handler.Counters;
            var providerTimes = timing.Times();

            string warmText = "";
            if (live)
            {
                handler.ResetCounters();
                sw.Restart();
                await svc.SearchAsync(q, TestContext.Current.CancellationToken);
                warmText = $" warm {sw.ElapsedMilliseconds} ms/{handler.Counters.Requests} req";
            }

            var list = result.Candidates;
            var top = list.FirstOrDefault();
            var ok = top != null && ReleaseRight(c, top);
            if (ok) rightFirst++;
            var wrong = list.Count(r => !RowRight(c, r));
            wrongRows += wrong;
            totalRows += list.Count;
            rightRows += list.Count - wrong;
            var filled = top == null ? new List<string>() : FieldChecks.Where(f => f.Has(top)).Select(f => f.Name).ToList();
            var missing = top == null ? new List<string>() : FieldChecks.Where(f => !f.Has(top)).Select(f => f.Name).ToList();
            if (ok) fieldsFilled += filled.Count;
            var status = string.Join(", ", result.Providers.Select(p => $"{Short(p.Provider)}:{p.Outcome}{(p.Outcome == ProviderOutcome.Ok ? p.ResultCount.ToString() : "")}"));
            report.AppendLine($"{(ok ? "OK " : "MISS")} {c.Id,-22} rows {list.Count,2} wrong {wrong,2} | top: {Describe(top)} | filled {filled.Count}/16 (no {string.Join(",", missing)}) | {status}");
            timings.Add($"{c.Id,-22} first {first.TotalMilliseconds,6:0} ms  done {cold.TotalMilliseconds,6:0} ms  req {reqCold,2}  {bytesCold / 1024.0,6:0.0} KB  [{providerTimes}]{warmText}");
            foreach (var r in list)
                rows.AppendLine($"{c.Id}\t{(RowRight(c, r) ? "right" : "WRONG")}\t{r.Title}\t{r.Artist}\t{r.Album}\t{r.Year}\t{r.Provider}\t{r.Confidence:0.00}\t{r.Edition}{(r.IsCleanEdition ? " clean" : "")}	{(r.MatchedAcrossScripts ? "cross" : "")}	{(q.Duration is { } qd && r.Duration is { } rd ? Math.Abs((qd - rd).TotalSeconds).ToString("0.0", CultureInfo.InvariantCulture) : "")}	{r.DiscNumber}.{r.TrackNumber}/{r.TrackCount}	{r.Composer}");
        }

        report.AppendLine();
        report.AppendLine($"Right release ranked first: {rightFirst} of {cases}");
        report.AppendLine($"Rows listed: {totalRows}, right {rightRows}, wrong (other song or other artist): {wrongRows}");
        report.AppendLine($"Fields filled on right top rows: {fieldsFilled} (avg {(rightFirst > 0 ? (double)fieldsFilled / rightFirst : 0):0.0} of 16)");
        report.AppendLine();
        report.AppendLine("Timings (" + (live ? "LIVE network" : record ? "record" : "replay, no network") + "):");
        foreach (var t in timings) report.AppendLine(t);
        report.AppendLine();
        report.Append(rows);
        _out.WriteLine(report.ToString());
        if (Environment.GetEnvironmentVariable("NOCTIS_MSBENCH_OUT") is { Length: > 0 } outFile)
            File.WriteAllText(outFile, report.ToString(), new UTF8Encoding(false));
        // NOCTIS_MSBENCH_PRUNE=1 (with RECORD): keep only the recordings this run used.
        handler.SaveRecordings(Environment.GetEnvironmentVariable("NOCTIS_MSBENCH_PRUNE") == "1" ? handler.Used : null);

        if (live || only is { Length: > 0 }) return;
        Assert.True(handler.Missing.Count == 0, "No recording for: " + string.Join(" ", handler.Missing.Take(5)));
        // Before (11-30, same recordings, judged the same way): 21 of 25 first, 276 of 575 rows
        // another song or another artist. The Korean file is matched across scripts on its
        // length ("Through the Night" by IU, capped low).
        // 12-05: + "everything i wanted" and "Whisper My Name" (27 cases).
        Assert.True(rightFirst >= 27, $"right release first: {rightFirst} of {cases}");
        Assert.Equal(0, wrongRows);
    }

    /// <summary>
    /// The bulk "Find Metadata" flow (MetadataFinderService: Deezer text search, MusicBrainz
    /// when Deezer has no strong hit) on the first 10 songs: requests and time per track. Same
    /// modes as the bench; it never calls the Find Metadata engine, Apple or any barcode lookup.
    /// </summary>
    [Fact]
    public async Task Bench_BulkFinder_RequestsAndTimePerTrack()
    {
        var live = Environment.GetEnvironmentVariable("NOCTIS_MSBENCH_LIVE") == "1";
        var record = Environment.GetEnvironmentVariable("NOCTIS_MSBENCH_RECORD") == "1";
        var handler = new FixtureHandler(SourceDir, Dir, live ? FixtureMode.Live : record ? FixtureMode.Record : FixtureMode.Replay);
        var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
        var finder = new Noctis.Services.MetadataFinderService(http, () => new AppSettings(), new Noctis.Services.DeezerMetadataService(http));
        var only = Environment.GetEnvironmentVariable("NOCTIS_MSBENCH_ONLY")?.Split(',', StringSplitOptions.RemoveEmptyEntries);
        var report = new StringBuilder();
        int total = 0;
        var cases = Cases().Where(c => c.Artist.Length > 0 && (only is not { Length: > 0 } || only.Contains(c.Id))).Take(10).ToList();
        foreach (var c in cases)
        {
            var track = new Track
            {
                Title = c.Title, Artist = c.Artist, Album = c.Album, AlbumArtist = c.AlbumArtist ?? c.Artist,
                Duration = TimeSpan.FromSeconds(c.Dur ?? 0), TrackNumber = c.Tn ?? 0, Year = c.Year ?? 0,
            };
            handler.ResetCounters();
            var sw = Stopwatch.StartNew();
            var hits = await finder.IdentifyAsync(track, TestContext.Current.CancellationToken);
            var (req, bytes) = handler.Counters;
            total += req;
            var top = hits.FirstOrDefault();
            report.AppendLine($"{c.Id,-22} req {req}  {sw.ElapsedMilliseconds,5} ms  {bytes / 1024.0,6:0.0} KB  top: {top?.Title} · {top?.Artist} · {top?.Album} ({top?.Confidence:0.00}, {top?.Source})");
        }
        report.AppendLine($"requests per track: {(double)total / Math.Max(1, cases.Count):0.0}");
        _out.WriteLine(report.ToString());
        if (Environment.GetEnvironmentVariable("NOCTIS_MSBENCH_BULK_OUT") is { Length: > 0 } outFile)
            File.WriteAllText(outFile, report.ToString(), new UTF8Encoding(false));
        handler.SaveRecordings();
        if (!live) Assert.True(handler.Missing.Count == 0, "No recording for: " + string.Join(" ", handler.Missing.Take(3)));
    }

    /// <summary>
    /// Re-judges the rows of a recorded bench output (NOCTIS_MSBENCH_ROWS = that file) with
    /// today's ground truth, and prints each row's relevance scores: how the thresholds were
    /// derived, and the "before" numbers of an engine that is no longer in the tree.
    /// </summary>
    [Fact]
    public void Bench_RelevanceScores_OfRecordedRows()
    {
        if (Environment.GetEnvironmentVariable("NOCTIS_MSBENCH_ROWS") is not { Length: > 0 } file) return;
        var cases = Cases().ToDictionary(c => c.Id);
        var lines = new List<(bool Right, double T, double A, string Text)>();
        var firstSeen = new HashSet<string>();
        int rightFirst = 0, rows = 0, wrong = 0;
        var right = new StringBuilder();
        foreach (var line in File.ReadAllLines(file))
        {
            var f = line.Split('\t');
            if (f.Length < 8 || !cases.TryGetValue(f[0], out var c)) continue;
            var q = c.ToQuery();
            var cand = new MetadataCandidate { Title = f[2], Artist = f[3], Album = f[4] };
            var ok = RowRight(c, cand);
            rows++;
            if (!ok) wrong++;
            else right.AppendLine($"{f[0]}\t{f[2]}\t{f[3]}\t{f[4]}");
            if (firstSeen.Add(f[0]) && ReleaseRight(c, cand)) rightFirst++;
            var t = Relevance.TitleScore(q.Title, f[2]);
            var a = Relevance.ArtistScore(q.Artist.Length > 0 ? q.Artist : q.AlbumArtist, f[3], f[2]);
            lines.Add((ok, t, a, $"{f[0]} | {f[2]} | {f[3]} | {f[4]}"));
        }
        var sb = new StringBuilder();
        sb.AppendLine($"Right release ranked first: {rightFirst} of {cases.Count}; rows {rows}, right {rows - wrong}, wrong {wrong}");
        foreach (var l in lines.OrderBy(l => l.Right).ThenBy(l => Math.Min(l.T, l.A)))
            sb.AppendLine($"{(l.Right ? "right" : "WRONG")} title {l.T:0.00} artist {l.A:0.00}  {l.Text}");
        File.WriteAllText(file + ".scores.txt", sb.ToString(), new UTF8Encoding(false));
        File.WriteAllText(file + ".right.tsv", right.ToString(), new UTF8Encoding(false));
    }

    private static string Short(string p) => p switch { "Apple Music" => "AM", "Deezer" => "DZ", "MusicBrainz" => "MB", _ => p };

    private static string Describe(MetadataCandidate? r)
        => r == null ? "(none)" : $"{r.Title} · {r.Artist} · {r.Album} · {r.Year} · {r.Confidence:P0} · {r.Provider}";

    private sealed class SyncProgress(Action<MetadataSearchResult> report) : IProgress<MetadataSearchResult>
    {
        public void Report(MetadataSearchResult value) => report(value);
    }

    /// <summary>Times each provider's own search (what one source costs, pacing included).</summary>
    private sealed class TimingProviders
    {
        private readonly Dictionary<string, TimeSpan> _times = new();
        public IReadOnlyList<IMetadataProvider> Providers { get; }
        public TimingProviders(IReadOnlyList<IMetadataProvider> inner) => Providers = inner.Select(p => (IMetadataProvider)new Timed(p, this)).ToList();
        public void Reset() { lock (_times) _times.Clear(); }
        public string Times() { lock (_times) return string.Join(" ", _times.Select(kv => $"{Short(kv.Key)} {kv.Value.TotalMilliseconds:0}")); }

        private sealed class Timed(IMetadataProvider inner, TimingProviders owner) : IMetadataProvider
        {
            public string Name => inner.Name;
            public TimeSpan Timeout => inner.Timeout;
            public bool IsEnabled(AppSettings settings) => inner.IsEnabled(settings);
            public async Task<IReadOnlyList<MetadataCandidate>> SearchAsync(MetadataQuery query, CancellationToken ct)
            {
                var sw = Stopwatch.StartNew();
                try { return await inner.SearchAsync(query, ct); }
                finally { lock (owner._times) owner._times[inner.Name] = sw.Elapsed; }
            }
        }
    }

    internal enum FixtureMode { Replay, Record, Live }

    /// <summary>
    /// Serves recorded responses by URL from one gzip'd JSON map (Fixtures/MetadataSearchBench/
    /// recordings.json.gz: URL → body, null for a 404). Record mode fetches what is missing
    /// (trimmed of fields no provider reads) and <see cref="SaveRecordings"/> writes the map
    /// back to the source tree; Live mode passes through. Counts requests and bytes.
    /// </summary>
    internal sealed class FixtureHandler : HttpMessageHandler
    {
        internal const string PackName = "recordings.json.gz";
        private static readonly object s_packGate = new();
        private static Dictionary<string, string?>? s_pack;

        private readonly string _writeDir;
        private readonly string _readDir;
        private readonly FixtureMode _mode;
        private readonly HttpMessageInvoker _net = new(new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All });
        private int _requests;
        private long _bytes;
        private bool _added;
        public List<string> Missing { get; } = new();
        /// <summary>URLs served, to keep only the recordings the engine asks for.</summary>
        public HashSet<string> Used { get; } = new();

        public FixtureHandler(string writeDir, string readDir, FixtureMode mode)
        {
            _writeDir = writeDir;
            _readDir = readDir;
            _mode = mode;
        }

        public (int Requests, long Bytes) Counters => (_requests, Interlocked.Read(ref _bytes));
        public void ResetCounters() { _requests = 0; Interlocked.Exchange(ref _bytes, 0); }

        private Dictionary<string, string?> Pack()
        {
            lock (s_packGate)
            {
                if (s_pack != null) return s_pack;
                var path = Path.Combine(_mode == FixtureMode.Record ? _writeDir : _readDir, PackName);
                if (!File.Exists(path)) return s_pack = new Dictionary<string, string?>();
                using var gz = new System.IO.Compression.GZipStream(File.OpenRead(path), System.IO.Compression.CompressionMode.Decompress);
                return s_pack = JsonSerializer.Deserialize<Dictionary<string, string?>>(gz) ?? new Dictionary<string, string?>();
            }
        }

        /// <summary>One recorded response (null when none or a 404).</summary>
        internal static string? Recorded(string url)
        {
            var replay = new FixtureHandler(Dir, Dir, FixtureMode.Replay);
            lock (s_packGate) return replay.Pack().GetValueOrDefault(url);
        }

        /// <summary>Record mode: writes the map (old and new recordings, or only the
        /// <paramref name="keep"/> ones) back to the source tree.</summary>
        public void SaveRecordings(IReadOnlySet<string>? keep = null)
        {
            if (_mode != FixtureMode.Record || (!_added && keep == null)) return;
            Dictionary<string, string?> map;
            lock (s_packGate) map = Pack().Where(kv => keep == null || keep.Contains(kv.Key)).OrderBy(kv => kv.Key, StringComparer.Ordinal)
                .ToDictionary(kv => kv.Key, kv => kv.Value);
            Directory.CreateDirectory(_writeDir);
            using var file = File.Create(Path.Combine(_writeDir, PackName));
            using var gz = new System.IO.Compression.GZipStream(file, System.IO.Compression.CompressionLevel.SmallestSize);
            JsonSerializer.Serialize(gz, map, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref _requests);
            var uri = request.RequestUri!;
            if (_mode == FixtureMode.Live)
            {
                var resp = await _net.SendAsync(request, ct);
                var body = await resp.Content.ReadAsByteArrayAsync(ct);
                Interlocked.Add(ref _bytes, body.Length);
                var copy = new HttpResponseMessage(resp.StatusCode) { Content = new ByteArrayContent(body) };
                foreach (var h in resp.Content.Headers) copy.Content.Headers.TryAddWithoutValidation(h.Key, h.Value);
                foreach (var h in resp.Headers) copy.Headers.TryAddWithoutValidation(h.Key, h.Value);
                return copy;
            }

            var url = uri.AbsoluteUri;
            string? recorded;
            bool known;
            lock (s_packGate) known = Pack().TryGetValue(url, out recorded);
            if (known)
            {
                lock (Used) Used.Add(url);
                if (recorded == null) return new HttpResponseMessage(HttpStatusCode.NotFound);
                Interlocked.Add(ref _bytes, Encoding.UTF8.GetByteCount(recorded));
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(recorded, Encoding.UTF8, "application/json") };
            }
            if (_mode == FixtureMode.Replay)
            {
                lock (Missing) Missing.Add(url);
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            // Record: the live answer, retried through MusicBrainz's load shedding (503).
            for (var attempt = 0; ; attempt++)
            {
                using var live = new HttpRequestMessage(HttpMethod.Get, uri);
                foreach (var h in request.Headers) live.Headers.TryAddWithoutValidation(h.Key, h.Value);
                using var resp = await _net.SendAsync(live, ct);
                if ((int)resp.StatusCode is 503 or 429 && attempt < 8)
                {
                    await Task.Delay(TimeSpan.FromSeconds(2), ct);
                    continue;
                }
                string? body = null;
                if (resp.StatusCode != HttpStatusCode.NotFound)
                {
                    resp.EnsureSuccessStatusCode();
                    body = Trim(await resp.Content.ReadAsStringAsync(ct));
                }
                lock (s_packGate) Pack()[url] = body;
                lock (Used) Used.Add(url);
                _added = true;
                if (body == null) return new HttpResponseMessage(HttpStatusCode.NotFound);
                Interlocked.Add(ref _bytes, Encoding.UTF8.GetByteCount(body));
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            }
        }

        // Fields no provider reads (prices, previews, country lists, pictures, tags), dropped so
        // the recordings stay small.
        private static readonly HashSet<string> Noise = new(StringComparer.Ordinal)
        {
            "previewUrl", "artworkUrl30", "artworkUrl60", "collectionCensoredName", "trackCensoredName", "artistViewUrl",
            "collectionPrice", "trackPrice", "currency", "country", "isStreamable", "collectionHdPrice", "trackRentalPrice",
            "trackHdPrice", "trackHdRentalPrice", "contentAdvisoryRating",
            "available_countries", "preview", "md5_image", "readable", "rank",
            "picture", "picture_small", "picture_medium", "picture_big", "picture_xl", "cover", "cover_small", "tracklist",
            "contributors", "gain", "share", "fans", "md5_origin", "media_version", "track_token",
            "tags", "aliases", "text-representation", "release-events", "iso-3166-1-codes", "packaging-id", "sort-name",
            "type-id", "primary-type-id", "secondary-type-ids", "artist-credit-id", "status-id", "format-id", "asin", "quality",
        };

        internal static string Trim(string json)
        {
            try
            {
                var node = JsonNode.Parse(json);
                Strip(node);
                return node?.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }) ?? json;
            }
            catch (JsonException) { return json; }
        }

        private static void Strip(JsonNode? n)
        {
            switch (n)
            {
                case JsonObject o:
                    foreach (var k in o.Select(p => p.Key).Where(Noise.Contains).ToList()) o.Remove(k);
                    foreach (var p in o.ToList()) Strip(p.Value);
                    break;
                case JsonArray a:
                    foreach (var x in a) Strip(x);
                    break;
            }
        }
    }
}

using Noctis.Models;
using Noctis.Services.LyricsStudio;

namespace Noctis.Services.Lyrics;

public sealed record LyricsBulkProgress(int Done, int Total, string CurrentTitle, string Outcome)
{
    /// <summary>The track this report is about (rows are matched by it, not by title).</summary>
    public Guid TrackId { get; init; }
    /// <summary>GitHub #228: songs the sources were busy for, still to be asked again at the end of the run.</summary>
    public int BusyLeft { get; init; }
    /// <summary>The run waits for busy sources before asking again about <see cref="BusyLeft"/> songs (no track).</summary>
    public bool Waiting { get; init; }
}

public sealed record LyricsBulkSummary(int Synced, int PlainOnly, int NotFound, int Skipped, int Failed)
{
    public int Total => Synced + PlainOnly + NotFound + Skipped + Failed + StillBusy;

    /// <summary>GitHub #228: songs with nothing found because a source was still busy (or down) after
    /// the run asked again; not recorded as looked up, so the next run asks about them.</summary>
    public int StillBusy { get; init; }

    /// <summary>Of <see cref="Synced"/>: saved with word timings.</summary>
    public int WordSynced { get; init; }
    /// <summary>Saved over lyrics the song already had (plain → synced, line → word).</summary>
    public int Upgraded { get; init; }
    /// <summary>Of <see cref="Skipped"/>: looked up in an earlier run and nothing better was found then.</summary>
    public int CheckedBefore { get; init; }
    /// <summary>Lyrics were found but the user's own lyrics file next to the song was left in place.</summary>
    public int KeptOwnFile { get; init; }
    /// <summary>A source said it was busy too often and was left alone for the rest of the run.</summary>
    public IReadOnlyList<string> BusySources { get; init; } = Array.Empty<string>();
    /// <summary>Songs that end the run with plain lyrics only: candidates for Lyrics Studio's timing.</summary>
    public IReadOnlyList<Track> PlainOnlyTracks { get; init; } = Array.Empty<Track>();
    /// <summary>A review run (<see cref="LyricsBulkOptions.ReviewOnly"/>): what was found and not saved yet.</summary>
    public IReadOnlyList<LyricsBulkFind> Finds { get; init; } = Array.Empty<LyricsBulkFind>();
}

/// <summary>Lyrics a review run found for a song, richer than what it has, waiting for the user's Save (GitHub #195).</summary>
/// <param name="Result">The find, already reduced to the preferred lyrics type.</param>
/// <param name="Rank">Its format: 3 word-synced, 2 line-synced, 1 plain.</param>
/// <param name="HadRank">What the song had when it was looked up (0 = no lyrics).</param>
public sealed record LyricsBulkFind(Track Track, LrcLibResult Result, string Source, int Rank, int HadRank);

/// <summary>How a fetch run treats songs that already have lyrics.</summary>
/// <param name="Upgrade">Also look up songs whose lyrics are plain or line-synced, and save a
/// richer find (word-synced over line-synced over plain). Off: only songs without synced lyrics.</param>
/// <param name="Recheck">Ask again about songs an earlier run already looked up.</param>
/// <param name="SyncedOnly">Save only synced finds: a plain find counts as "nothing better" even for a
/// song without lyrics (the lyrics page's "Upgrade plain lyrics", GitHub #194, keeps the plain lyrics it shows).</param>
/// <param name="ReviewOnly">Look up but save nothing: the finds come back in <see cref="LyricsBulkSummary.Finds"/>
/// for the user to pick from, and <see cref="ILyricsBulkService.ApplyAsync"/> saves the picked ones (GitHub #195).</param>
/// <param name="RetryBusy">GitHub #228: songs that ended with sources busy are asked again at the end of the run,
/// after a wait (<see cref="LyricsBulkService.BusyRetryWaits"/>). Find Lyrics' dialog; not the one-song lookups.</param>
/// <param name="ArtistOverrides">GitHub #232: the artist name to search under, by the songs' own artist
/// (trimmed; the dictionary's comparer applies). Used for the lookup and its match check only, never
/// written to the tags; a song with an override is asked again even when an earlier run checked it.</param>
/// <param name="Background">GitHub #283: a run nobody waits for (Find lyrics for new songs / the whole library):
/// its reads of the music folders run at Windows' background disk priority. Off for the Find Lyrics dialog.</param>
public sealed record LyricsBulkOptions(bool Upgrade = false, bool Recheck = false, bool SyncedOnly = false, bool ReviewOnly = false,
    bool RetryBusy = false, IReadOnlyDictionary<string, string>? ArtistOverrides = null, bool Background = false)
{
    /// <summary>The artist <paramref name="track"/> is looked up under: its override, else its own.</summary>
    public string LookupArtist(Track track)
    {
        var own = track.Artist?.Trim() ?? string.Empty;
        return ArtistOverrides is { } map && map.TryGetValue(own, out var name) && !string.IsNullOrWhiteSpace(name)
            ? name.Trim()
            : own;
    }

    /// <summary>The user gave <paramref name="track"/>'s artist another name to search under.</summary>
    public bool HasOverride(Track track) => !string.Equals(LookupArtist(track), track.Artist?.Trim() ?? string.Empty, StringComparison.Ordinal);
}

/// <summary>One online source a bulk run can ask, in the lyrics page's Auto order.</summary>
public sealed record LyricsBulkSource(
    string Name,
    Func<AppSettings, bool> IsEnabled,
    Func<string, string, double, CancellationToken, Task<LrcLibResult?>> SearchAsync)
{
    /// <summary>Least spacing between two requests to this source; null = <see cref="LyricsBulkService.SourceInterval"/>
    /// (lrcmux allows 60 a minute, GitHub #219).</summary>
    public TimeSpan? MinInterval { get; init; }
}

public interface ILyricsBulkService
{
    /// <summary>Fetches LRCLIB lyrics for tracks that have no synced lyrics yet and saves them.</summary>
    Task<LyricsBulkSummary> FetchAsync(IReadOnlyList<Track> tracks, IProgress<LyricsBulkProgress>? progress, CancellationToken ct);

    /// <summary>Fetches with <paramref name="options"/>: every enabled source, richest format first, upgrades and resume.</summary>
    Task<LyricsBulkSummary> FetchAsync(IReadOnlyList<Track> tracks, LyricsBulkOptions options, IProgress<LyricsBulkProgress>? progress, CancellationToken ct)
        => FetchAsync(tracks, progress, ct);

    /// <summary>Saves the finds of a review run the user kept (GitHub #195), as a normal run would have.</summary>
    Task<LyricsBulkSummary> ApplyAsync(IReadOnlyList<LyricsBulkFind> finds, IProgress<LyricsBulkProgress>? progress, CancellationToken ct)
        => Task.FromResult(new LyricsBulkSummary(0, 0, 0, 0, 0));

    /// <summary>
    /// GitHub #219: of <paramref name="tracks"/>, the ones a default run would not skip as "checked
    /// before", judged from the ledger and the library rows alone (no file is read). The row's rank
    /// never exceeds what a run detects, so a song left out here is one a run would skip too.
    /// </summary>
    IReadOnlyList<Track> WithoutRecentLookups(IReadOnlyList<Track> tracks) => tracks;

    /// <summary>GitHub #283: folds the lookup ledger's journal of new entries into its file (end of a
    /// whole-library pass, shutdown). Between those, runs only append what they recorded.</summary>
    void CompactLedger() { }

    /// <summary>Removes app-written lyrics from the tracks.</summary>
    Task<int> RemoveAsync(IReadOnlyList<Track> tracks, IProgress<LyricsBulkProgress>? progress, CancellationToken ct);
}

/// <summary>
/// Bulk lyrics over a selection or the whole library (Discord, Cosmo 11-02: "a mass search of
/// all your songs … finding word-synced lyrics for all"). Each song is looked up in the sources
/// switched on in Settings, in the lyrics page's Auto order, stopping at the first answer with
/// the format the user prefers (Settings ▸ Lyrics ▸ Preferred lyrics type) — so most songs cost
/// one or two requests, not one per source. The richest answer is saved through
/// <see cref="LyricsWriter"/> (word timings as .elrc + a line-level .lrc), never over the user's
/// own lyrics file. Polite to the servers: two songs in flight, each source paced and backed off
/// on 429/503 (<see cref="PoliteGate"/>). Resumable: what was looked up is kept in a ledger, so a
/// stopped run continues where it left off. One library save at the end commits the store.
/// </summary>
public sealed class LyricsBulkService : ILyricsBulkService
{
    private readonly ILrcLibService _lrcLib;
    private readonly LyricsWriter _writer;
    private readonly ILibraryService _library;
    private readonly Func<AppSettings> _settings;
    private readonly Func<IReadOnlyList<LyricsBulkSource>>? _sources;
    private readonly string? _ledgerPath;

    /// <summary>Spacing between two requests to one source.</summary>
    internal TimeSpan SourceInterval { get; init; } = TimeSpan.FromMilliseconds(350);
    /// <summary>One request's time box.</summary>
    internal TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(20);
    /// <summary>Test seam: the gates' clock and wait.</summary>
    internal Func<DateTime>? Clock { get; init; }
    internal Func<TimeSpan, CancellationToken, Task>? Delay { get; init; }
    /// <summary>Test seam: what each song has now, sidecars included (reads the folders).</summary>
    internal Func<IReadOnlyList<Track>, CancellationToken, IReadOnlyList<LyricsFormat>> DetectFormats { get; init; }
        = ExistingLyricsLoader.DetectFormats;
    // One lock per song: two runs on the same song (the background lookup and Find Lyrics) save one at a time.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, object> _saveLocks = new();
    /// <summary>Retries of one song at one source after a busy answer.</summary>
    internal const int BusyRetries = 2;
    /// <summary>GitHub #228: the waits before each later pass over the songs sources were busy for. Live
    /// 11-11: Musixmatch's 403 rate-limit block lasted between one and two minutes.</summary>
    internal TimeSpan[] BusyRetryWaits { get; init; } = { TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(120) };
    /// <summary>GitHub #283: how often a run writes its progress to the ledger (and once at its end).</summary>
    internal TimeSpan LedgerSaveInterval { get; init; } = TimeSpan.FromSeconds(30);

    // GitHub #283: one ledger for every run of this service, read once. Each run (a batch of 200 songs
    // of the background lookup) used to read the whole file, and write it back every 25 songs.
    private BulkRunLedger? _ledger;
    private readonly object _ledgerGate = new();

    public void CompactLedger()
    {
        BulkRunLedger? ledger;
        lock (_ledgerGate) ledger = _ledger;
        ledger?.Compact();
    }

    /// <summary>The shared ledger once a run or sweep has used it (tests).</summary>
    internal BulkRunLedger? CurrentLedger { get { lock (_ledgerGate) return _ledger; } }

    private BulkRunLedger Ledger()
    {
        BulkRunLedger ledger;
        lock (_ledgerGate)
        {
            if (_ledger is null) return _ledger = new BulkRunLedger(_ledgerPath, Clock);
            ledger = _ledger;
        }
        ledger.Refresh();
        return ledger;
    }

    public LyricsBulkService(ILrcLibService lrcLib, LyricsWriter writer, ILibraryService library, Func<AppSettings> settings,
        Func<IReadOnlyList<LyricsBulkSource>>? sources = null, string? ledgerPath = null)
    {
        _lrcLib = lrcLib;
        _writer = writer;
        _library = library;
        _settings = settings;
        _sources = sources;
        _ledgerPath = ledgerPath;
    }

    public Task<LyricsBulkSummary> FetchAsync(IReadOnlyList<Track> tracks, IProgress<LyricsBulkProgress>? progress, CancellationToken ct)
        => FetchAsync(tracks, new LyricsBulkOptions(), progress, ct);

    public async Task<LyricsBulkSummary> FetchAsync(IReadOnlyList<Track> tracks, LyricsBulkOptions options, IProgress<LyricsBulkProgress>? progress, CancellationToken ct)
    {
        int synced = 0, word = 0, plainOnly = 0, notFound = 0, skipped = 0, failed = 0, done = 0, upgraded = 0, before = 0, keptOwn = 0;
        var settings = SafeSettings();
        var embed = settings.LyricsStudioEmbedTags;
        var preferred = LyricsSaveOptions.ParsePreferredType(settings.LyricsPreferredType);
        // The format worth stopping at: the preferred one (word-synced by default).
        var target = preferred switch
        {
            LyricsPreferredType.LineSynced => 2,
            LyricsPreferredType.Plain => 1,
            _ => LyricsSearchSelector.WordSyncedRank,
        };
        var sources = EnabledSources(settings);
        var gates = sources.ToDictionary(s => s.Name, s => new PoliteGate(s.MinInterval ?? SourceInterval, Clock, Delay));
        var ledger = Ledger();
        var plainLeft = new System.Collections.Concurrent.ConcurrentBag<Track>();
        var finds = new System.Collections.Concurrent.ConcurrentBag<(int Index, LyricsBulkFind Find)>();
        var busyLeft = new System.Collections.Concurrent.ConcurrentBag<(int Index, Track Track)>();
        var total = tracks.Count;

        // What each song has now, sidecars included (a .elrc next to the file is word-synced even
        // when the store holds nothing) — read off the caller's thread, once for the whole list.
        // GitHub #283: a background run reads at background disk priority, so playback and a scan go first.
        // DetectFormats holds no lock while it reads (ExistingLyricsLoader.SidecarFormat, LyricsStore.Read).
        var formats = await Task.Run(() => options.Background
            ? BackgroundMode.Run(() => DetectFormats(tracks, ct))
            : DetectFormats(tracks, ct), ct).ConfigureAwait(false);

        var gate = new SemaphoreSlim(2, 2);
        var work = tracks.Select(async (track, i) =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var have = Rank(formats[i]);
                string outcome;
                if (track.NoLyrics)
                {
                    // Marked as having no lyrics (GitHub #162): not searched, whatever it has.
                    Interlocked.Increment(ref skipped);
                    outcome = "marked as no lyrics";
                }
                else if (have >= target || (!options.Upgrade && have >= 2))
                {
                    Interlocked.Increment(ref skipped);
                    outcome = have >= LyricsSearchSelector.WordSyncedRank ? "already word-synced" : have >= 2 ? "already synced" : "already has lyrics";
                    // GitHub #283: timed lyrics its library row does not show (a sidecar): the daily
                    // library sweep queued such a song, and re-read its lyrics file, every day forever.
                    if (have >= 2 && !options.ReviewOnly && RowRank(track) < 2) ledger.RecordHad(track.Id, have);
                }
                else if (!options.Recheck && !options.HasOverride(track) && ledger.CheckedRecently(track.Id, have))
                {
                    Interlocked.Increment(ref skipped);
                    Interlocked.Increment(ref before);
                    outcome = "checked before";
                    if (have == 1) plainLeft.Add(track);
                }
                else
                {
                    var (o, busy) = await LookUpAsync(track, i, have).ConfigureAwait(false);
                    outcome = o;
                    if (busy) busyLeft.Add((i, track));
                }
                var n = Interlocked.Increment(ref done);
                progress?.Report(new LyricsBulkProgress(n, total, track.Title ?? string.Empty, outcome) { TrackId = track.Id });
                ledger.SaveIfDue(LedgerSaveInterval);
            }
            finally
            {
                gate.Release();
            }
        }).ToList();

        // One song asked of the sources. Busy: nothing found while a source was busy or down; not
        // counted yet, the song may be asked again at the end of the run (GitHub #228).
        async Task<(string Outcome, bool Busy)> LookUpAsync(Track track, int i, int have)
        {
            string outcome;
            try
            {
                var (best, bestSource, complete) = await FindBestAsync(track, options.LookupArtist(track), sources, gates, target, ct).ConfigureAwait(false);
                var found = LyricsSearchSelector.FormatRank(best);
                // Judged by what would be saved, not by the find (GitHub #215/#216): a find
                // written as plain text never "upgrades" a song, and synced lyrics are only
                // ever replaced by richer ones (word > line > plain).
                var kept = best is null || found == 0 ? null : ViewModels.LyricsViewModel.ApplyPreferredType(best, preferred);
                var keptRank = kept is null ? 0 : KeptRank(kept, found, preferred);
                if (best is null || kept is null)
                {
                    if (have == 0 && !complete)
                    {
                        // GitHub #283: a background run asks no second time; it waits longer each day it fails.
                        if (options.Background && !options.RetryBusy) ledger.RecordIncomplete(track.Id, have);
                        return ("sources busy", true);
                    }
                    if (have == 0) Interlocked.Increment(ref notFound); else Interlocked.Increment(ref skipped);
                    outcome = have == 0 ? "not found" : "nothing better";
                    if (have == 1) plainLeft.Add(track);
                }
                else if (keptRank <= have || (options.SyncedOnly && keptRank < 2))
                {
                    Interlocked.Increment(ref skipped);
                    outcome = "nothing better";
                    if (have == 1) plainLeft.Add(track);
                }
                else if (options.ReviewOnly)
                {
                    // Nothing is written: the user picks from the finds, then ApplyAsync saves.
                    finds.Add((i, new LyricsBulkFind(track, kept, bestSource, keptRank, have)));
                    outcome = keptRank >= LyricsSearchSelector.WordSyncedRank ? "found word-synced" : keptRank >= 2 ? "found synced" : "found plain";
                }
                else if (Save(track, best, found, have, preferred, embed) is not { } r)
                {
                    // Another run saved something at least as rich meanwhile.
                    Interlocked.Increment(ref skipped);
                    outcome = "nothing better";
                }
                else
                {
                    if (r.KeptOwn) Interlocked.Increment(ref keptOwn);
                    if (have > 0) Interlocked.Increment(ref upgraded);
                    if (r.Synced) Interlocked.Increment(ref synced);
                    else { Interlocked.Increment(ref plainOnly); plainLeft.Add(track); }
                    if (r.Word) Interlocked.Increment(ref word);
                    outcome = r.Outcome;
                }
                // Only a complete answer (no source busy or down) counts as looked up. A review
                // run saved nothing: its songs are looked up again unless their finds get saved.
                if (complete && !options.ReviewOnly) ledger.Record(track.Id, Math.Max(have, keptRank));
                // GitHub #283: cut off by a busy or broken source. Not recorded, a background run asked
                // about it again every day for as long as that source kept failing.
                else if (!complete && options.Background && !options.ReviewOnly) ledger.RecordIncomplete(track.Id, Math.Max(have, keptRank));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                Interlocked.Increment(ref failed);
                outcome = "failed";
                if (options.Background && !options.ReviewOnly) ledger.RecordIncomplete(track.Id, have);
                DebugLogger.Warn(DebugLogger.Category.Lyrics, "Bulk.FetchFailed", $"{track.Title}: {ex.Message}");
            }
            return (outcome, false);
        }

        try { await Task.WhenAll(work).ConfigureAwait(false); }
        catch (OperationCanceledException) { /* partial results below are still valid */ }

        // GitHub #228: the songs sources were busy for are asked again after a wait, a pass or two,
        // one song at a time; only those still busy after that end the run "sources busy".
        var retry = busyLeft.OrderBy(b => b.Index).ToList();
        try
        {
            for (var pass = 0; options.RetryBusy && pass < BusyRetryWaits.Length && retry.Count > 0; pass++)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Report(new LyricsBulkProgress(done, total, string.Empty, "waiting") { BusyLeft = retry.Count, Waiting = true });
                await (Delay ?? Task.Delay)(BusyRetryWaits[pass], ct).ConfigureAwait(false);
                foreach (var g in gates.Values) g.Reset();
                var still = new List<(int Index, Track Track)>();
                for (var k = 0; k < retry.Count; k++)
                {
                    var (i, track) = retry[k];
                    var (outcome, busy) = await LookUpAsync(track, i, 0).ConfigureAwait(false);
                    if (busy) still.Add((i, track));
                    progress?.Report(new LyricsBulkProgress(done, total, track.Title ?? string.Empty, outcome)
                    {
                        TrackId = track.Id,
                        BusyLeft = retry.Count - k - 1 + still.Count,
                    });
                }
                retry = still;
            }
        }
        catch (OperationCanceledException) { /* the songs not asked again stay "sources busy" */ }

        ledger.Save();
        if (synced + plainOnly > 0)
            await CommitAsync(tracks).ConfigureAwait(false);
        return new LyricsBulkSummary(synced, plainOnly, notFound, skipped, failed)
        {
            WordSynced = word,
            Upgraded = upgraded,
            CheckedBefore = before,
            KeptOwnFile = keptOwn,
            StillBusy = retry.Count,
            BusySources = gates.Where(g => g.Value.GaveUp).Select(g => g.Key).ToList(),
            PlainOnlyTracks = plainLeft.Distinct().ToList(),
            Finds = finds.OrderBy(f => f.Index).Select(f => f.Find).ToList(),
        };
    }

    public async Task<LyricsBulkSummary> ApplyAsync(IReadOnlyList<LyricsBulkFind> finds, IProgress<LyricsBulkProgress>? progress, CancellationToken ct)
    {
        int synced = 0, word = 0, plainOnly = 0, upgraded = 0, keptOwn = 0, failed = 0;
        var settings = SafeSettings();
        var embed = settings.LyricsStudioEmbedTags;
        var preferred = LyricsSaveOptions.ParsePreferredType(settings.LyricsPreferredType);
        var ledger = Ledger();
        var plainLeft = new List<Track>();
        await Task.Run(() =>
        {
            for (var i = 0; i < finds.Count; i++)
            {
                if (ct.IsCancellationRequested) break;
                var f = finds[i];
                string outcome;
                try
                {
                    // The find is already the preferred type: reducing it again changes nothing.
                    if (Save(f.Track, f.Result, f.Rank, f.HadRank, preferred, embed) is not { } r)
                    {
                        progress?.Report(new LyricsBulkProgress(i + 1, finds.Count, f.Track.Title ?? string.Empty, "nothing better") { TrackId = f.Track.Id });
                        continue;
                    }
                    if (r.KeptOwn) keptOwn++;
                    if (f.HadRank > 0) upgraded++;
                    if (r.Synced) synced++;
                    else { plainOnly++; plainLeft.Add(f.Track); }
                    if (r.Word) word++;
                    outcome = r.Outcome;
                    ledger.Record(f.Track.Id, Math.Max(f.HadRank, f.Rank));
                }
                catch (Exception ex)
                {
                    failed++;
                    outcome = "failed";
                    DebugLogger.Warn(DebugLogger.Category.Lyrics, "Bulk.ApplyFailed", $"{f.Track.Title}: {ex.Message}");
                }
                progress?.Report(new LyricsBulkProgress(i + 1, finds.Count, f.Track.Title ?? string.Empty, outcome) { TrackId = f.Track.Id });
            }
        }, CancellationToken.None).ConfigureAwait(false);
        ledger.Save();
        if (synced + plainOnly > 0)
            await CommitAsync(finds.Select(f => f.Track).ToList()).ConfigureAwait(false);
        return new LyricsBulkSummary(synced, plainOnly, 0, 0, failed)
        {
            WordSynced = word,
            Upgraded = upgraded,
            KeptOwnFile = keptOwn,
            PlainOnlyTracks = plainLeft,
        };
    }

    /// <summary>Saves <paramref name="best"/> (format <paramref name="found"/>) for a song that had format
    /// <paramref name="have"/>, reduced to the preferred type, through <see cref="LyricsWriter"/> (so per
    /// Settings ▸ Lyrics ▸ Save lyrics to, never over the user's own lyrics file). Null when the song
    /// meanwhile holds something at least as rich (another run on it saved first): nothing is written.</summary>
    private (string Outcome, bool Synced, bool Word, bool KeptOwn)? Save(
        Track track, LrcLibResult best, int found, int have, LyricsPreferredType preferred, bool embed)
    {
        lock (_saveLocks.GetOrAdd(track.Id, _ => new object()))
            return SaveLocked(track, best, found, have, preferred, embed);
    }

    private (string Outcome, bool Synced, bool Word, bool KeptOwn)? SaveLocked(
        Track track, LrcLibResult best, int found, int have, LyricsPreferredType preferred, bool embed)
    {
        // "have" was read when this run started; a run that saved this song since has changed the row.
        if (found <= RowRank(track)) return null;
        var kept = ViewModels.LyricsViewModel.ApplyPreferredType(best, preferred);
        var syncedText = SyncedToWrite(kept);
        var saved = _writer.SaveDetailed(track, kept.PlainLyrics, syncedText, embed, replaceForeignSidecar: false);
        string outcome;
        bool isSynced = false, isWord = false;
        if (found >= 2 && syncedText is not null)
        {
            isSynced = true;
            if (found >= LyricsSearchSelector.WordSyncedRank && preferred == LyricsPreferredType.WordSynced)
            {
                isWord = true;
                outcome = have > 0 ? "upgraded to word-synced" : "word-synced";
            }
            else outcome = have > 0 ? "upgraded to synced" : "synced";
        }
        else outcome = "plain lyrics";
        if (saved.KeptForeignSidecar) outcome += " (your lyrics file kept)";
        return (outcome, isSynced, isWord, saved.KeptForeignSidecar);
    }

    /// <summary>The format a find keeps once reduced to the preferred type, as <see cref="Save"/> counts it.</summary>
    private static int KeptRank(LrcLibResult kept, int found, LyricsPreferredType preferred)
    {
        if (found >= 2 && SyncedToWrite(kept) is not null)
            return found >= LyricsSearchSelector.WordSyncedRank && preferred == LyricsPreferredType.WordSynced
                ? LyricsSearchSelector.WordSyncedRank : 2;
        return 1;
    }

    /// <summary>The song's rank from its library row alone (no file read).</summary>
    private static int RowRank(Track track) => Rank(LyricsFormatDetector.Detect(track.Lyrics, track.SyncedLyrics));

    /// <summary>
    /// GitHub #283: <see cref="RowRank"/> for a whole-library pass: one listing of the lyrics store, then a
    /// read only for the songs that have stored lyrics, outside the store's small cache (the songs the
    /// lyrics page works with stay in it). The sweep used to probe the store two or three times per song.
    /// </summary>
    private static Func<Track, int> RowRanker(IReadOnlyList<Track> tracks)
    {
        IReadOnlySet<Guid>? stored = null;
        foreach (var t in tracks)
        {
            if (t.AttachedLyricsStore is not { } store) continue;
            stored = store.StoredIds();
            break;
        }
        return t =>
        {
            var (plain, synced) = t.ReadLyricsForSearch(stored);
            return Rank(LyricsFormatDetector.Detect(plain, synced));
        };
    }

    public IReadOnlyList<Track> WithoutRecentLookups(IReadOnlyList<Track> tracks)
    {
        var ledger = Ledger();
        // A run ranks a song by its sidecar when it has a timed one (always rank 2 or 3), else by the
        // row: so min(row, 2) never exceeds the run's rank, and the ledger can only skip here what it
        // would skip there (an entry counts when its rank is at most the song's). GitHub #283: a row
        // with timed lyrics (rank 2+, also timed text in the plain field) is skipped by a default run,
        // and so is a song a run last found with timed lyrics of its own (a sidecar).
        var rowRank = RowRanker(tracks);
        return tracks.Where(t =>
        {
            var row = rowRank(t);
            return row < 2 && !ledger.CheckedRecently(t.Id, row) && !ledger.HadTimedLyrics(t.Id);
        }).ToList();
    }

    private static int Rank(LyricsFormat f) => f switch
    {
        LyricsFormat.Elrc => LyricsSearchSelector.WordSyncedRank,
        LyricsFormat.Lrc => 2,
        LyricsFormat.Plain => 1,
        _ => 0,
    };

    /// <summary>
    /// Asks the sources in order until one has the target format; the richest answer wins, an
    /// earlier source a tie. <c>Complete</c> is false when a source that might have done better
    /// was busy or failed, so the song is looked up again next run. GitHub #232: when nothing at
    /// all is found under a joined credit ("Tim Neuhaus &amp; The Cabinet"), the sources are asked
    /// once more under its first name ("Tim Neuhaus"; live 11-11: LRCLIB 0 results, then 1 synced),
    /// and after that under the album artist when that is another name.
    /// </summary>
    private async Task<(LrcLibResult? Best, string Source, bool Complete)> FindBestAsync(
        Track track, string artist, IReadOnlyList<LyricsBulkSource> sources, Dictionary<string, PoliteGate> gates, int target, CancellationToken ct)
    {
        var first = await FindBestAsAsync(track, artist, sources, gates, target, ct).ConfigureAwait(false);
        if (first.Best is not null) return first;
        var primary = LyricsSearchSelector.PrimaryArtist(artist);
        var complete = first.Complete;
        if (primary.Length > 0 && !string.Equals(primary, artist.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            var second = await FindBestAsAsync(track, primary, sources, gates, target, ct).ConfigureAwait(false);
            complete &= second.Complete;
            if (second.Best is not null) return (second.Best, second.Source, complete);
        }
        // Still nothing: once more under the album artist when the song is credited to another
        // name (Discord 12-13, Anonymoussaurus).
        if (LrcLibLookup.AlbumArtistAlternate(artist, track.AlbumArtist) is { } album
            && !string.Equals(album, primary, StringComparison.OrdinalIgnoreCase))
        {
            var third = await FindBestAsAsync(track, album, sources, gates, target, ct).ConfigureAwait(false);
            return (third.Best, third.Source, complete && third.Complete);
        }
        return (null, first.Source, complete);
    }

    private async Task<(LrcLibResult? Best, string Source, bool Complete)> FindBestAsAsync(
        Track track, string artist, IReadOnlyList<LyricsBulkSource> sources, Dictionary<string, PoliteGate> gates, int target, CancellationToken ct)
    {
        LrcLibResult? best = null;
        var bestRank = 0;
        var bestSource = string.Empty;
        var complete = true;
        var title = track.Title ?? string.Empty;
        var duration = track.Duration.TotalSeconds;
        foreach (var source in sources)
        {
            if (bestRank >= target) break;
            var gate = gates[source.Name];
            if (gate.GaveUp) { complete = false; continue; }
            for (var attempt = 0; ; attempt++)
            {
                await gate.WaitTurnAsync(ct).ConfigureAwait(false);
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(RequestTimeout);
                    var result = await source.SearchAsync(artist, title, duration, timeout.Token).ConfigureAwait(false);
                    gate.ReportOk();
                    var rank = result is { Instrumental: true } ? 0 : LyricsSearchSelector.FormatRank(result);
                    if (rank > bestRank) { best = result; bestRank = rank; bestSource = source.Name; }
                    break;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex) when (IsBusy(ex))
                {
                    gate.ReportBusy(RetryAfterOf(ex));
                    if (attempt >= BusyRetries || gate.GaveUp) { complete = false; break; }
                }
                catch (Exception ex)
                {
                    // Down, timed out or a bad answer: this source has nothing for this song now.
                    complete = false;
                    DebugLogger.Warn(DebugLogger.Category.Lyrics, "Bulk.SourceFailed", $"{source.Name} / {title}: {ex.Message}");
                    break;
                }
            }
        }
        return (best, bestSource, complete);
    }

    private static TimeSpan? RetryAfterOf(Exception ex) => ex switch
    {
        LyricsProviderException p => p.RetryAfter,
        BusyResponseException b => b.RetryAfter,
        _ => null,
    };

    private static bool IsBusy(Exception ex) => ex switch
    {
        LyricsProviderException p => p.IsBusy,
        HttpRequestException { StatusCode: System.Net.HttpStatusCode.TooManyRequests or System.Net.HttpStatusCode.ServiceUnavailable } => true,
        _ => false,
    };

    /// <summary>The sources switched on in Settings; LRCLIB alone when the app wired none.</summary>
    private IReadOnlyList<LyricsBulkSource> EnabledSources(AppSettings settings)
    {
        IReadOnlyList<LyricsBulkSource> all;
        try { all = _sources?.Invoke() ?? Array.Empty<LyricsBulkSource>(); }
        catch { all = Array.Empty<LyricsBulkSource>(); }
        if (all.Count == 0)
            all = new[] { new LyricsBulkSource("LRCLIB", s => s.LrcLibEnabled, (a, t, d, c) => LrcLibLookup.FetchAsync(_lrcLib, a, t, d, c)) };
        return all.Where(s => { try { return s.IsEnabled(settings); } catch { return false; } }).ToList();
    }

    /// <summary>The synced text a result is saved as: its Lyricsfile's word timings as ELRC when it
    /// has them, else its synced lyrics (as the lyrics page saves, LyricsViewModel.SyncedToWrite).</summary>
    internal static string? SyncedToWrite(LrcLibResult result) =>
        (result.HasLyricsfile ? LyricsfileParser.ToElrc(result.Lyricsfile) : null)
        // Untimed text in the synced slot is plain lyrics, not synced ones (GitHub #215).
        ?? (Noctis.Helpers.LyricsTextHelper.ContainsTimestamps(result.SyncedLyrics) ? result.SyncedLyrics : null);

    public async Task<int> RemoveAsync(IReadOnlyList<Track> tracks, IProgress<LyricsBulkProgress>? progress, CancellationToken ct)
    {
        var removed = 0;
        var embed = Safe(() => _settings().LyricsStudioEmbedTags);
        // Lyrics saved inside the audio files (GitHub #135) live in the tags: clear those too.
        var tags = embed || Safe(() => LyricsSaveOptions.ParseTarget(_settings().LyricsSaveTarget).WritesTags());
        await Task.Run(() =>
        {
            for (var i = 0; i < tracks.Count; i++)
            {
                if (ct.IsCancellationRequested) break;
                var t = tracks[i];
                var had = !string.IsNullOrWhiteSpace(t.Lyrics) || !string.IsNullOrWhiteSpace(t.SyncedLyrics)
                          || (!string.IsNullOrWhiteSpace(t.FilePath) && LyricsSidecarLocator.CandidatePaths(t.FilePath, ".lrc").Any(File.Exists));
                _writer.Remove(t, clearTags: tags);
                if (had) removed++;
                progress?.Report(new LyricsBulkProgress(i + 1, tracks.Count, t.Title ?? string.Empty, had ? "removed" : "nothing to remove") { TrackId = t.Id });
            }
        }, CancellationToken.None).ConfigureAwait(false);
        if (removed > 0) await CommitAsync(tracks).ConfigureAwait(false);
        return removed;
    }

    private async Task CommitAsync(IReadOnlyCollection<Track> tracks)
    {
        // GitHub #283: the lyrics only (their own store), not a rewrite of the whole library file.
        try { await _library.SaveLyricsAsync(tracks).ConfigureAwait(false); }
        catch (Exception ex) { DebugLogger.Warn(DebugLogger.Category.Lyrics, "Bulk.SaveFailed", ex.Message); }
    }

    private AppSettings SafeSettings()
    {
        try { return _settings(); } catch { return new AppSettings(); }
    }

    private static bool Safe(Func<bool> read)
    {
        try { return read(); } catch { return false; }
    }
}

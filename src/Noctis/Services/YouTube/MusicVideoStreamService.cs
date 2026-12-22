using Noctis.Localization;
using Noctis.Models;

namespace Noctis.Services.YouTube;

/// <summary>A resolved music video stream for the lyrics page.</summary>
public sealed record MusicVideoStream(string VideoId, string Url, DateTime ExpiresUtc, bool IsUserChoice)
{
    /// <summary>How long before its expiry a stream is resolved again.</summary>
    public static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(5);

    public bool NeedsRefresh(DateTime nowUtc) => nowUtc >= ExpiresUtc - RefreshMargin;
}

/// <summary>The last music video lookup was refused (bot check) or could not read the browser sign-in.</summary>
public sealed record MusicVideoProblem(YtDlpFailureKind Kind, string Message, DateTime AtUtc);

/// <summary>Why a lookup gave no stream (12-16: the player retries some, and says why for others).</summary>
public enum MusicVideoLookupFailure
{
    /// <summary>Nothing to play (no choice and automatic off, "no video", no good match, offline, yt-dlp missing).</summary>
    None,
    /// <summary>The run failed on its way (a timeout, a dropped connection, a yt-dlp error): worth another try soon.</summary>
    Transient,
    /// <summary>The video itself cannot play here (removed, private, blocked in this country, age-restricted).</summary>
    Unplayable,
    /// <summary>YouTube's bot check or the browser sign-in (see <see cref="MusicVideoStreamService.LastProblem"/>).</summary>
    Access,
}

/// <summary>A lookup's stream, or why there is none (<see cref="Message"/>: what the user can be told).</summary>
public sealed record MusicVideoLookup(MusicVideoStream? Stream, MusicVideoLookupFailure Failure = MusicVideoLookupFailure.None, string? Message = null)
{
    public static readonly MusicVideoLookup Nothing = new((MusicVideoStream?)null);
}

/// <summary>
/// Music videos streamed from YouTube behind the lyrics (Discord #feedback 11-25, "Automatic
/// YouTube Music Video Streaming"). Core, not a plugin: the synced video layer, yt-dlp and its
/// installer are core already, and the lyrics page needs the result in its own layers.
/// <para>
/// Order per song: the user's choice (a video or "no video") always wins; otherwise, with
/// "Find music videos automatically" on, the remembered automatic match, else a YouTube search
/// scored by <see cref="MusicVideoMatcher"/>. The chosen id is persisted per song
/// (<see cref="MusicVideoChoiceStore"/>); the stream URL (it expires after some hours) only in
/// memory. A search that found nothing is remembered for <see cref="NoMatchRetry"/> so a song
/// without a video does not search on every play; a failure (offline, yt-dlp missing) is not
/// remembered at all.
/// </para>
/// <para>
/// YouTube's "confirm you're not a bot" (11-25): the automatic search, resolve, refresh and
/// recovery stop for <see cref="BotCheckCooldown"/> instead of asking again per song (saved
/// choices stay); the dialog still asks when the user does, and the message shows there and
/// in Settings (<see cref="LastProblem"/>) until a run gets through.
/// </para>
/// </summary>
public sealed class MusicVideoStreamService
{
    public const int SearchCount = 8;
    public static readonly TimeSpan NoMatchRetry = TimeSpan.FromDays(14);
    /// <summary>Longest a resolved URL is reused, whatever its own expiry says.</summary>
    public static readonly TimeSpan MaxUrlLifetime = TimeSpan.FromHours(5);
    /// <summary>A URL without an expiry is reused this long.</summary>
    public static readonly TimeSpan UnknownUrlLifetime = TimeSpan.FromHours(1);
    private const int MaxCachedUrls = 32;
    /// <summary>After a bot check, nothing automatic asks YouTube again for this long.</summary>
    public static readonly TimeSpan BotCheckCooldown = TimeSpan.FromMinutes(30);

    private readonly IYouTubeVideoSource _source;
    private readonly MusicVideoChoiceStore _store;
    private readonly object _cacheLock = new();
    private readonly Dictionary<string, (string Url, DateTime Expires)> _urls = new(StringComparer.Ordinal);
    private readonly object _problemLock = new();
    private DateTime _coolDownUntil = DateTime.MinValue;
    private MusicVideoProblem? _lastProblem;

    internal Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;

    /// <summary>What the decoder opens for a stream URL (the app: <see cref="StreamRangeProxy"/>;
    /// null: the URL itself).</summary>
    public Func<string, string>? Relay { get; init; }

    /// <summary>Lines a video up with the song by its sound (12-16; null: no line-up).</summary>
    public MusicVideoAligner? Aligner { get; init; }

    /// <summary>The tallest stream asked for (Settings › Music videos › Video quality).</summary>
    public int MaxHeight { get; set; } = YtDlpParsing.StreamMaxHeight;

    /// <summary>The URL cache's key: a video at a height.</summary>
    private string CacheKey(string videoId) => videoId + "@" + MaxHeight;

    /// <summary>A song's choice changed (the dialog): the player re-resolves when it is the current song.</summary>
    public event EventHandler<Guid>? ChoiceChanged;

    /// <summary><see cref="LastProblem"/> changed (raised on the calling thread, any thread).</summary>
    public event EventHandler? ProblemChanged;

    /// <summary>The last run's bot check / sign-in failure; null once a run got through.</summary>
    public MusicVideoProblem? LastProblem { get { lock (_problemLock) return _lastProblem; } }

    /// <summary>A bot check was hit less than <see cref="BotCheckCooldown"/> ago: nothing automatic runs yt-dlp.</summary>
    public bool IsCoolingDown { get { lock (_problemLock) return Clock() < _coolDownUntil; } }

    /// <summary>
    /// Records a failed yt-dlp run: a bot check starts the cool-down, a bot check or cookie
    /// failure becomes <see cref="LastProblem"/>, and so does any other yt-dlp failure Noctis
    /// has no message for, quoting yt-dlp's first ERROR line (11-26; a video that is gone is
    /// that video's matter, not a note). True when it became <see cref="LastProblem"/>.
    /// </summary>
    public bool NoteFailure(Exception ex)
    {
        MusicVideoProblem problem;
        lock (_problemLock)
        {
            var now = Clock();
            if (YtDlpAccessException.Find(ex) is { } access)
            {
                if (access.Kind == YtDlpFailureKind.BotCheck) _coolDownUntil = now + BotCheckCooldown;
                problem = new MusicVideoProblem(access.Kind, access.Message, now);
            }
            else if (ex is YtDlpRunException run && !YtDlpParsing.IsUnplayableHere(run.Stderr))
                problem = new MusicVideoProblem(YtDlpFailureKind.Other, Loc.T("MusicVideo.LastLookupFailed", run.Message), now);
            else
                return false;
            _lastProblem = problem;
        }
        DebugLogger.Warn(DebugLogger.Category.State, "MusicVideo.AccessProblem",
            problem.Kind == YtDlpFailureKind.BotCheck ? $"{problem.Kind}, paused {BotCheckCooldown.TotalMinutes:0} min" : problem.Kind.ToString());
        ProblemChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    /// <summary>Ends the cool-down and clears the message (a run got through, or the sign-in setting changed).</summary>
    public void ClearProblem()
    {
        bool changed;
        lock (_problemLock)
        {
            changed = _lastProblem != null || _coolDownUntil != DateTime.MinValue;
            _lastProblem = null;
            _coolDownUntil = DateTime.MinValue;
        }
        if (changed) ProblemChanged?.Invoke(this, EventArgs.Empty);
    }

    private void NoteSuccess() => ClearProblem();

    private bool SkipForCoolDown(string what)
    {
        if (!IsCoolingDown) return false;
        DebugLogger.Info(DebugLogger.Category.State, "MusicVideo.CoolingDown", what);
        return true;
    }

    public MusicVideoStreamService(IYouTubeVideoSource source, MusicVideoChoiceStore store)
    {
        _source = source;
        _store = store;
    }

    public IYouTubeVideoSource Source => _source;

    /// <summary>The per-song choices ("Save this video" keeps its file on them).</summary>
    public MusicVideoChoiceStore Store => _store;
    public bool IsToolAvailable => _source.IsAvailable;

    public MusicVideoChoice? GetChoice(Track track) => _store.Get(track.Id);

    /// <summary>
    /// The stream for <paramref name="track"/>, or null (no choice and automatic off, "no
    /// video", nothing good enough found, yt-dlp missing or offline). Never throws except
    /// for cancellation.
    /// </summary>
    public async Task<MusicVideoStream?> FindForTrackAsync(Track track, bool autoFind, CancellationToken ct) =>
        (await LookUpForTrackAsync(track, autoFind, ct).ConfigureAwait(false)).Stream;

    /// <summary>Most automatic picks passed over in one lookup because their video cannot play here.</summary>
    public const int MaxUnplayablePicks = 2;

    /// <summary><see cref="FindForTrackAsync"/> with the reason when there is no stream (12-16).</summary>
    public async Task<MusicVideoLookup> LookUpForTrackAsync(Track track, bool autoFind, CancellationToken ct)
    {
        var choice = _store.Get(track.Id);
        if (choice?.Source == MusicVideoChoiceSource.User)
        {
            if (choice.Kind == MusicVideoChoiceKind.NoVideo || string.IsNullOrEmpty(choice.VideoId)) return MusicVideoLookup.Nothing;
            return await StreamForAsync(choice.VideoId, isUser: true, track, forget: false, ct).ConfigureAwait(false);
        }

        if (!autoFind || !_source.IsAvailable) return MusicVideoLookup.Nothing;
        // Automatic picks whose video cannot play here (age-restricted, removed): passed over.
        var unplayable = new HashSet<string>(StringComparer.Ordinal);

        // An automatic match made by an older matcher is searched again (once: the new match is
        // stored with the current version). A user's choice above never is.
        if (choice?.Source == MusicVideoChoiceSource.Auto && choice.MatcherVersion >= MusicVideoMatcher.Version)
        {
            if (choice.Kind == MusicVideoChoiceKind.Video && !string.IsNullOrEmpty(choice.VideoId))
            {
                var remembered = await StreamForAsync(choice.VideoId, isUser: false, track, forget: true, ct).ConfigureAwait(false);
                if (remembered.Stream != null || _store.Get(track.Id) != null) return remembered;
                // The remembered video is gone (or cannot play here): fall through and search again.
                unplayable.Add(choice.VideoId);
            }
            else if (choice.Kind == MusicVideoChoiceKind.NoVideo && Clock() - choice.UpdatedUtc < NoMatchRetry)
            {
                return MusicVideoLookup.Nothing;
            }
        }

        if (SkipForCoolDown("search")) return new MusicVideoLookup(null, MusicVideoLookupFailure.Access, LastProblem?.Message);
        IReadOnlyList<YouTubeVideoInfo> results;
        try
        {
            results = await _source.SearchAsync(MusicVideoMatcher.SearchQuery(track.Artist, track.Title), SearchCount, ct).ConfigureAwait(false);
            NoteSuccess();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            DebugLogger.Warn(DebugLogger.Category.State, "MusicVideo.SearchFailed", ex.Message);
            // offline / yt-dlp trouble / bot check: not remembered, a later play tries again
            NoteFailure(ex);
            return Failed(ex);
        }

        ct.ThrowIfCancellationRequested();
        var pageRead = new HashSet<string>(StringComparer.Ordinal);
        results = await FillChannelDataAsync(results, track, pageRead, ct).ConfigureAwait(false);
        var resolving = new Dictionary<string, Task<string>>(StringComparer.Ordinal);
        while (true)
        {
            var open = unplayable.Count == 0 ? results : results.Where(r => !unplayable.Contains(r.Id)).ToList();
            var best = await PickMovingAsync(open, track, pageRead, resolving, ct).ConfigureAwait(false);
            // The user may have picked meanwhile (the dialog): theirs stays.
            if (_store.Get(track.Id)?.Source == MusicVideoChoiceSource.User) return MusicVideoLookup.Nothing;
            if (best is null && unplayable.Count > 0)
            {
                // Only videos that cannot play here matched: nothing is remembered, so the next
                // play searches again (as before 12-16), instead of "no match" for two weeks.
                _store.Remove(track.Id);
                DebugLogger.Info(DebugLogger.Category.State, "MusicVideo.AutoMatch", $"none playable of {results.Count}");
                return MusicVideoLookup.Nothing;
            }
            SetChoice(NewChoice(track, best is null ? MusicVideoChoiceKind.NoVideo : MusicVideoChoiceKind.Video,
                MusicVideoChoiceSource.Auto, best), track);
            DebugLogger.Info(DebugLogger.Category.State, "MusicVideo.AutoMatch",
                best is null ? $"none of {open.Count}" : $"{best.Id} of {open.Count}");
            if (best is null) return MusicVideoLookup.Nothing;
            var found = await StreamForAsync(best.Id, isUser: false, track, forget: true, ct, resolving.GetValueOrDefault(best.Id)).ConfigureAwait(false);
            if (found.Failure != MusicVideoLookupFailure.Unplayable || unplayable.Count >= MaxUnplayablePicks) return found;
            // 12-16: an age-restricted (or removed) official video left the song with nothing; the
            // next candidate of the same search plays instead.
            unplayable.Add(best.Id);
            DebugLogger.Info(DebugLogger.Category.State, "MusicVideo.Unplayable", $"{best.Id}: trying the next candidate");
        }
    }

    /// <summary>A failed run as a lookup: the video's own matter, YouTube's bot check / the sign-in, or a passing trouble.</summary>
    private static MusicVideoLookup Failed(Exception ex)
    {
        if (UnplayableStderr(ex) is { } stderr)
            return new MusicVideoLookup(null, MusicVideoLookupFailure.Unplayable,
                Loc.T(YtDlpParsing.IsAgeRestrictedError(stderr) ? "MusicVideo.AgeRestricted" : "MusicVideo.VideoUnavailable"));
        if (YtDlpAccessException.Find(ex) is { } access)
            return new MusicVideoLookup(null, MusicVideoLookupFailure.Access, access.Message);
        // A run that failed on its way (a timeout, a dropped connection, YouTube's 5xx). yt-dlp
        // missing or blocked after its update (a wrapped message) is not worth an early retry.
        return ex is YtDlpRunException or IOException or HttpRequestException or TimeoutException
            ? new MusicVideoLookup(null, MusicVideoLookupFailure.Transient, ex.Message)
            : new MusicVideoLookup(null, MusicVideoLookupFailure.None, ex.Message);
    }

    private static string? UnplayableStderr(Exception ex)
    {
        for (var e = ex; e != null; e = e.InnerException)
            if (e is YtDlpRunException run && YtDlpParsing.IsUnplayableHere(run.Stderr)) return run.Stderr;
        return null;
    }

    /// <summary>
    /// A search that came back without channel data (12-13 b): the results that could still win
    /// (<see cref="MusicVideoMatcher.ToLookUp"/>) are read from their own pages, which carry the
    /// channel, the verified flag and the views, so the official upload is told from a re-upload
    /// titled like it. A look-up that fails keeps the search's entry.
    /// </summary>
    private async Task<IReadOnlyList<YouTubeVideoInfo>> FillChannelDataAsync(IReadOnlyList<YouTubeVideoInfo> results, Track track, ISet<string> pageRead, CancellationToken ct)
    {
        var missing = MusicVideoMatcher.ToLookUp(results, track.Artist, track.Title, track.Duration.TotalSeconds, track.Album);
        if (missing.Count == 0) return results;
        var filled = results.ToList();
        var found = 0;
        foreach (var r in missing)
        {
            try
            {
                var info = await _source.GetInfoAsync(YouTubeLinks.WatchUrl(r.Id), ct).ConfigureAwait(false);
                var at = filled.IndexOf(r);
                if (info?.Id == r.Id && at >= 0)
                {
                    filled[at] = info;
                    pageRead.Add(r.Id);
                    found++;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                DebugLogger.Warn(DebugLogger.Category.State, "MusicVideo.LookUpFailed", ex.Message);
            }
        }
        DebugLogger.Info(DebugLogger.Category.State, "MusicVideo.ChannelLookUps", $"{found} of {missing.Count} looked up ({results.Count} results)");
        return filled;
    }

    /// <summary>Most automatic candidates whose picture is read for one song (GitHub #307).</summary>
    public const int MaxPictureChecks = 3;

    /// <summary>Most storyboard sheets read for one candidate (one covers a song-length video).</summary>
    public const int MaxSheetsPerCheck = 3;

    /// <summary>
    /// The automatic pick (GitHub #307): the matcher's candidates best first, each one's
    /// storyboard read (<see cref="StillPictureCheck"/>); a still picture (an audio upload titled
    /// like the song, CtkUJb22oSQ) is passed over for the next. Unknown (no storyboard, offline,
    /// a sheet that does not decode) takes the candidate as before. At most
    /// <see cref="MaxPictureChecks"/> are read; when those are all stills, there is no video.
    /// </summary>
    /// <remarks>
    /// Discord 12-18 ("loading times are way slower now at first"): reading a candidate's picture
    /// takes a page read of 4 to 5 s (measured, MusicVideoFirstLookupTimingProbe), and its stream
    /// address another run as long. The address is asked for at the same time, in
    /// <paramref name="resolving"/>, so a moving picture (nearly every one) has it ready.
    /// </remarks>
    private async Task<YouTubeVideoInfo?> PickMovingAsync(IReadOnlyList<YouTubeVideoInfo> results, Track track, ISet<string> pageRead,
        IDictionary<string, Task<string>> resolving, CancellationToken ct)
    {
        var candidates = MusicVideoMatcher.Candidates(results, track.Artist, track.Title, track.Duration.TotalSeconds, track.Album);
        for (var i = 0; i < candidates.Count; i++)
        {
            if (i == MaxPictureChecks)
            {
                DebugLogger.Info(DebugLogger.Category.State, "MusicVideo.StillPictures", $"{i} stills, {candidates.Count - i} left unchecked");
                return null;
            }
            var c = candidates[i];
            ResolveAhead(c.Id, resolving, ct);
            var reading = await ReadPictureAsync(c, pageRead, ct).ConfigureAwait(false);
            if (reading.Verdict != StillPictureVerdict.Still)
            {
                DebugLogger.Info(DebugLogger.Category.State, "MusicVideo.PictureCheck", $"{c.Id} {reading}");
                return c;
            }
            DebugLogger.Info(DebugLogger.Category.State, "MusicVideo.StillPicture", $"{c.Id} {reading}");
        }
        return null;
    }

    /// <summary>Starts a candidate's stream address while its picture is read. Not while cooling
    /// down, and not when the address is known already; a failure is seen by whoever awaits it
    /// (<see cref="StreamForAsync"/>), or by no one when the candidate is passed over.</summary>
    private void ResolveAhead(string videoId, IDictionary<string, Task<string>> resolving, CancellationToken ct)
    {
        if (resolving.ContainsKey(videoId) || IsCoolingDown) return;
        lock (_cacheLock)
        {
            if (_urls.TryGetValue(CacheKey(videoId), out var hit) && Clock() < hit.Expires - MusicVideoStream.RefreshMargin) return;
        }
        Task<string> run;
        try { run = _source.ResolveStreamUrlAsync(videoId, MaxHeight, ct); }
        catch (Exception ex) { run = Task.FromException<string>(ex); }
        _ = run.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        resolving[videoId] = run;
    }

    /// <summary>The sheets read of a storyboard: all of a short one, else the first, the middle
    /// and the last, so a video that starts on a still and moves later is seen moving.</summary>
    internal static IReadOnlyList<YouTubeStoryboardSheet> SheetsToRead(YouTubeStoryboard storyboard)
    {
        var sheets = storyboard.Sheets;
        if (sheets.Count <= MaxSheetsPerCheck) return sheets;
        return new[] { sheets[0], sheets[sheets.Count / 2], sheets[^1] };
    }

    /// <summary>
    /// A candidate's picture: its storyboard from the search result or from its page read for
    /// channel data, else from one page read now (one yt-dlp run), then its sheets (small
    /// image GETs). Never throws except for cancellation; any trouble is Unknown.
    /// </summary>
    private async Task<StillPictureReading> ReadPictureAsync(YouTubeVideoInfo video, ISet<string> pageRead, CancellationToken ct)
    {
        try
        {
            var storyboard = video.Storyboard;
            if (storyboard is null && !pageRead.Contains(video.Id))
            {
                if (IsCoolingDown) return StillPictureReading.Unknown;
                var info = await _source.GetInfoAsync(YouTubeLinks.WatchUrl(video.Id), ct).ConfigureAwait(false);
                pageRead.Add(video.Id);
                storyboard = info?.Id == video.Id ? info.Storyboard : null;
            }
            if (storyboard is not { Sheets.Count: > 0 }) return StillPictureReading.Unknown;
            var sheets = new List<(byte[]? Encoded, int RealTiles)>();
            foreach (var sheet in SheetsToRead(storyboard))
                sheets.Add((await _source.GetStoryboardSheetAsync(sheet.Url, ct).ConfigureAwait(false), storyboard.RealTiles(sheet)));
            if (sheets.All(s => s.Encoded is null)) return StillPictureReading.Unknown;
            return StillPictureCheck.Classify(sheets, storyboard.TileWidth, storyboard.TileHeight, storyboard.Rows, storyboard.Columns);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            DebugLogger.Warn(DebugLogger.Category.State, "MusicVideo.PictureCheckFailed", $"{video.Id} {ex.Message}");
            return StillPictureReading.Unknown;
        }
    }

    /// <summary>The same video again with a fresh URL (the old one is about to expire).</summary>
    public async Task<MusicVideoStream?> RefreshAsync(MusicVideoStream stream, CancellationToken ct)
    {
        lock (_cacheLock) _urls.Remove(CacheKey(stream.VideoId));
        if (SkipForCoolDown("refresh")) return null;
        try
        {
            var url = await _source.ResolveStreamUrlAsync(stream.VideoId, MaxHeight, ct).ConfigureAwait(false);
            NoteSuccess();
            return stream with { Url = url, ExpiresUtc = Remember(CacheKey(stream.VideoId), url) };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            DebugLogger.Warn(DebugLogger.Category.State, "MusicVideo.RefreshFailed", ex.Message);
            NoteFailure(ex);
            return null;
        }
    }

    /// <summary>The search the "Wrong video?" dialog lists, best match first. The user asked, so
    /// it runs during a cool-down too; a bot check / sign-in failure is recorded and rethrown.</summary>
    public async Task<IReadOnlyList<YouTubeVideoInfo>> SearchCandidatesAsync(Track track, CancellationToken ct)
    {
        IReadOnlyList<YouTubeVideoInfo> results;
        try
        {
            results = await _source.SearchAsync(MusicVideoMatcher.SearchQuery(track.Artist, track.Title), SearchCount, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            NoteFailure(ex);
            throw;
        }
        NoteSuccess();
        return MusicVideoMatcher.Rank(results, track.Artist, track.Title, track.Duration.TotalSeconds, track.Album);
    }

    /// <summary>A pasted link's video (the dialog), recorded like <see cref="SearchCandidatesAsync"/>.</summary>
    public async Task<YouTubeVideoInfo?> LookUpLinkAsync(string url, CancellationToken ct)
    {
        YouTubeVideoInfo? info;
        try
        {
            info = await _source.GetInfoAsync(url, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            NoteFailure(ex);
            throw;
        }
        NoteSuccess();
        return info;
    }

    /// <summary>The user's video for this song: it wins over any automatic match from now on.</summary>
    public void SetUserVideo(Track track, YouTubeVideoInfo video)
    {
        SetChoice(NewChoice(track, MusicVideoChoiceKind.Video, MusicVideoChoiceSource.User, video), track);
        ChoiceChanged?.Invoke(this, track.Id);
    }

    /// <summary>"Don't use a video for this song".</summary>
    public void SetNoVideo(Track track)
    {
        SetChoice(NewChoice(track, MusicVideoChoiceKind.NoVideo, MusicVideoChoiceSource.User, null), track);
        ChoiceChanged?.Invoke(this, track.Id);
    }

    /// <summary>Back to automatic: the user's choice (and a remembered match) is forgotten, and
    /// with it a saved copy of that video (the automatic match decides anew).</summary>
    public void ClearChoice(Track track)
    {
        var old = _store.Get(track.Id);
        _store.Remove(track.Id);
        if (old?.SavedFile is { Length: > 0 } file) SavedCopyReleased?.Invoke(this, (track, file));
        ChoiceChanged?.Invoke(this, track.Id);
    }

    /// <summary>
    /// A song's choice moved off the video its saved copy is of (another video, "no video", back to
    /// automatic; by the user or by a new automatic match): that copy goes (review 12-01: the old
    /// copy kept playing as the song's own clip and the new pick had no visible effect). Raised
    /// after the store changed, with the copy's path; <see cref="MusicVideoSaver"/> removes it.
    /// </summary>
    public event EventHandler<(Track Track, string File)>? SavedCopyReleased;

    /// <summary>Stores a new choice; a saved copy and the video offset stay only with the same video.</summary>
    private void SetChoice(MusicVideoChoice choice, Track track)
    {
        var old = _store.Get(track.Id);
        if (old is { Kind: MusicVideoChoiceKind.Video } && choice.Kind == MusicVideoChoiceKind.Video
            && choice.VideoId != null && string.Equals(choice.VideoId, old.VideoId, StringComparison.Ordinal))
        {
            choice.VideoOffsetMs = old.VideoOffsetMs;
            choice.VideoOffsetByUser = old.VideoOffsetByUser;
            choice.AlignedVideoId = old.AlignedVideoId;
        }
        if (old?.SavedFile is { Length: > 0 } file)
        {
            var sameVideo = choice.Kind == MusicVideoChoiceKind.Video && choice.VideoId != null
                            && string.Equals(choice.VideoId, old.SavedVideoId ?? old.VideoId, StringComparison.Ordinal);
            if (sameVideo)
            {
                choice.SavedFile = file;
                choice.SavedVideoId = old.SavedVideoId ?? old.VideoId;
                _store.Set(choice);
                return;
            }
            _store.Set(choice);
            SavedCopyReleased?.Invoke(this, (track, file));
            return;
        }
        _store.Set(choice);
    }

    /// <summary>Settings › Reset Everything: every song's choice and the stream addresses held.</summary>
    public void ClearChoices()
    {
        _store.Clear();
        lock (_cacheLock) _urls.Clear();
    }

    private MusicVideoChoice NewChoice(Track track, MusicVideoChoiceKind kind, MusicVideoChoiceSource source, YouTubeVideoInfo? video) => new()
    {
        TrackKey = MusicVideoChoiceStore.KeyFor(track.Id),
        MatchKey = MusicVideoMatcher.MatchKey(track.Artist, track.Title),
        Artist = track.Artist ?? string.Empty,
        Title = track.Title ?? string.Empty,
        DurationSeconds = (int)Math.Round(track.Duration.TotalSeconds),
        Kind = kind,
        Source = source,
        VideoId = video?.Id,
        VideoTitle = video?.Title,
        UpdatedUtc = Clock(),
        MatcherVersion = source == MusicVideoChoiceSource.Auto ? MusicVideoMatcher.Version : 0,
    };

    /// <param name="resolving">The address already asked for (<see cref="ResolveAhead"/>), else null.</param>
    private async Task<MusicVideoLookup> StreamForAsync(string videoId, bool isUser, Track track, bool forget, CancellationToken ct, Task<string>? resolving = null)
    {
        lock (_cacheLock)
        {
            if (_urls.TryGetValue(CacheKey(videoId), out var hit) && Clock() < hit.Expires - MusicVideoStream.RefreshMargin)
                return new MusicVideoLookup(new MusicVideoStream(videoId, hit.Url, hit.Expires, isUser));
        }
        // The saved choice stays as it is; it is resolved once the cool-down is over.
        if (SkipForCoolDown("resolve")) return new MusicVideoLookup(null, MusicVideoLookupFailure.Access, LastProblem?.Message);
        try
        {
            var url = await (resolving ?? _source.ResolveStreamUrlAsync(videoId, MaxHeight, ct)).ConfigureAwait(false);
            NoteSuccess();
            return new MusicVideoLookup(new MusicVideoStream(videoId, url, Remember(CacheKey(videoId), url), isUser));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            DebugLogger.Warn(DebugLogger.Category.State, "MusicVideo.ResolveFailed", ex.Message);
            NoteFailure(ex);
            // An automatic match whose video is gone (or age-restricted) is dropped, so the next
            // play searches again.
            if (forget && UnplayableStderr(ex) != null) _store.Remove(track.Id);
            return Failed(ex);
        }
    }

    private DateTime Remember(string key, string url)
    {
        var now = Clock();
        var expires = YtDlpParsing.StreamUrlExpiry(url) ?? now + UnknownUrlLifetime;
        if (expires > now + MaxUrlLifetime) expires = now + MaxUrlLifetime;
        lock (_cacheLock)
        {
            if (_urls.Count >= MaxCachedUrls && !_urls.ContainsKey(key))
            {
                var oldest = _urls.OrderBy(kv => kv.Value.Expires).First().Key;
                _urls.Remove(oldest);
            }
            _urls[key] = (url, expires);
        }
        return expires;
    }
}

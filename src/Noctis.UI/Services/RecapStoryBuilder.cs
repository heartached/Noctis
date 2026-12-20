using Noctis.Models;

namespace Noctis.Services;

/// <summary>
/// Builds a <see cref="RecapStory"/> for a period. The figures and the top lists are the Wrap's
/// (<see cref="WrapStatsBuilder"/>: the same 30-second rule, minute rule, primary-artist grouping
/// and per-device play ends), so the story and the Statistics page agree. One more pass over the
/// log, by the same rules, adds what only the slides show: the first song, listening time per
/// artist and album, the songs behind the peak hour and the busiest bar, the new artists and
/// songs, the file formats and the most played hi-res album. Pure: events in, story out.
/// </summary>
public static class RecapStoryBuilder
{
    /// <summary>Fewer counted plays than this in the period: "not enough listening yet" instead of
    /// a story. Ten plays of at least three songs fill every slide that has to be there (the
    /// opening, time listened, when, top songs) with something worth showing; below that the
    /// story would be a run of near-empty cards.</summary>
    public const int MinimumPlays = 10;

    /// <summary>Different songs a story needs, beside <see cref="MinimumPlays"/>.</summary>
    public const int MinimumSongs = 3;

    /// <summary>Where a slide's song would start: a fixed share of its length (Noctis has no
    /// chorus finder; research 12-19, 3.1).</summary>
    public const double ClipStartShare = 0.30;

    private const int ListCount = 3;
    private const int WallCount = 15;

    /// <summary>How long each slide plays at 1x (the approved mockup's timings, 75 s in all).</summary>
    public static TimeSpan DurationOf(RecapSlideKind kind) => TimeSpan.FromSeconds(kind switch
    {
        RecapSlideKind.Opening => 4,
        RecapSlideKind.Minutes => 7,
        RecapSlideKind.When => 7,
        RecapSlideKind.Genres => 6,
        RecapSlideKind.Artists => 6,
        RecapSlideKind.TopArtist => 7,
        RecapSlideKind.Songs => 8,
        RecapSlideKind.Album => 7,
        RecapSlideKind.Discoveries => 6,
        RecapSlideKind.Quality => 5,
        RecapSlideKind.Compare => 6,
        _ => 6,
    });

    /// <summary>One counted play inside the period.</summary>
    private readonly record struct Play(PlayHistoryEvent Event, DateTime Local, Track? Track, double Minutes, string? ArtistKey, string SongKey);

    /// <param name="stats">The Wrap's figures for the period when the caller has them (a saved
    /// period of a finished year); null builds them from the log as the Wrap does.</param>
    /// <param name="artistImage">The portrait for an artist name (the app's cache; file checks, so
    /// call off the UI thread); null: none.</param>
    /// <param name="fileExists">Whether a song's file is there to play (the app: File.Exists, off the
    /// UI thread); null: every library file counts as there. A slide whose song cannot play takes
    /// the next song of its subject that can.</param>
    /// <param name="songCover">A cover for a song the library no longer holds, by artist and title
    /// (the app: its saved online lookups, <c>RecapCoverLookup.Cached</c>; disk only, so call off
    /// the UI thread); null: none. Asked before the stand-in of the artist's other songs.</param>
    public static RecapStory Build(
        IReadOnlyList<PlayHistoryEvent> events,
        IReadOnlyDictionary<Guid, Track> tracksById,
        WrapPeriod period,
        DateTime nowLocal,
        WrapStats? stats = null,
        IReadOnlyList<WrapDay>? savedDays = null,
        Func<string, string?>? artistImage = null,
        Func<string, bool>? fileExists = null,
        Func<string, string, string?>? songCover = null)
    {
        stats ??= WrapStatsBuilder.Build(events, tracksById, period, nowLocal, savedDays);
        var log = WrapStatsBuilder.Chronological(events);

        DateTime periodStart, periodEnd;
        if (period.IsAllTime)
        {
            periodStart = log.Count > 0 ? log[0].PlayedAtUtc.ToLocalTime().Date : nowLocal.Date;
            periodEnd = nowLocal.Date.AddDays(1);
        }
        else
        {
            periodStart = period.Start;
            periodEnd = period.End;
        }
        var running = period.IsAllTime || nowLocal < periodEnd;
        var lastDay = running ? nowLocal.Date : periodEnd.AddDays(-1);
        if (lastDay < periodStart) lastDay = periodStart;
        var firstDay = period.IsAllTime ? stats.RecordedSince ?? periodStart : periodStart;

        if (stats.TotalPlays < MinimumPlays || stats.UniqueTracks < MinimumSongs)
        {
            return new RecapStory
            {
                Period = period, FirstDay = firstDay, LastDay = lastDay, IsRunning = running, Stats = stats,
                IsEnough = false,
                Slides = new[] { new RecapSlide { Kind = RecapSlideKind.NotEnough, Duration = DurationOf(RecapSlideKind.NotEnough) } },
            };
        }

        // ── One pass, by the Wrap's rules ──
        var ends = new WrapStatsBuilder.PlayEnds(log);
        var resolver = new WrapStatsBuilder.TrackResolver(tracksById);
        var artistKeys = new WrapStatsBuilder.ArtistKeys();
        var logStart = log.Count > 0 ? log[0].PlayedAtUtc.ToLocalTime() : DateTime.MaxValue;
        var reachesBack = logStart < periodStart;

        var plays = new List<Play>();
        var artistsBefore = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var songsBefore = new HashSet<string>(StringComparer.Ordinal);
        var artistFirst = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < log.Count; i++)
        {
            var e = log[i];
            var local = e.PlayedAtUtc.ToLocalTime();
            if (local >= periodEnd) break; // oldest first
            var ran = ends.Ran(i);
            if (ran < WrapStatsBuilder.MinimumPlay) continue;
            // The Wrap's artist: the name the Artists page files the song under.
            var track = resolver.Resolve(e);
            var key = artistKeys.Of(e, track);
            var artistKey = key.Length > 0 ? key : null;
            if (artistKey != null) artistFirst.TryAdd(artistKey, local);
            if (local < periodStart)
            {
                if (artistKey != null) artistsBefore.Add(artistKey);
                if (reachesBack) songsBefore.Add(SongKey(track, e));
                continue;
            }
            var minutes = e.Skipped ? 0 : WrapStatsBuilder.Heard(track, ran).TotalMinutes;
            plays.Add(new Play(e, local, track, minutes, artistKey, SongKey(track, e)));
        }

        // A cover for a play the library can no longer place (its file was removed or moved and
        // re-added under another id, and title + artist find nothing): the cover of the artist's
        // other library songs, the one their plays in the period use most (then the one most of
        // their songs carry). Without it the slides drew an empty box where the song was the
        // year's first or top song. Covers the library holds only: no file is read here.
        Dictionary<string, string>? artistCovers = null;
        string? ArtistCover(string? artistKey)
        {
            if (string.IsNullOrEmpty(artistKey)) return null;
            artistCovers ??= ArtistCovers(tracksById, plays);
            return artistCovers.TryGetValue(artistKey, out var path) ? path : null;
        }
        string? LostCover(string? artist, string? title)
        {
            if (songCover == null || string.IsNullOrWhiteSpace(artist) || string.IsNullOrWhiteSpace(title)) return null;
            try { return songCover(artist, title); }
            catch { return null; }
        }
        RecapSong Song(Play p, int count) => SongWith(p, count, p.Track?.AlbumArtworkPath
            ?? (p.Track == null ? LostCover(p.Event.Artist, p.Event.Title) : null)
            ?? ArtistCover(p.ArtistKey));

        // Songs, as the Wrap groups and names them (the latest play's title and artist).
        var songGroups = plays.GroupBy(p => p.SongKey, StringComparer.Ordinal)
            .Select(g => (Key: g.Key, Plays: g.Count(), Latest: g.MaxBy(p => p.Local)))
            .ToList();
        RecapSong SongOf((string Key, int Plays, Play Latest) g) => Song(g.Latest, g.Plays);
        var songByName = new Dictionary<(string, string), (string Key, int Plays, Play Latest)>();
        foreach (var g in songGroups.OrderByDescending(g => g.Plays))
            songByName.TryAdd((Title(g.Latest), ArtistOf(g.Latest)), g);
        RecapSong? TopSongOf(IEnumerable<Play> subset)
        {
            var best = subset.GroupBy(p => p.SongKey, StringComparer.Ordinal)
                .Select(g => (Plays: g.Count(), Latest: g.MaxBy(p => p.Local)))
                .OrderByDescending(g => g.Plays).ThenByDescending(g => g.Latest.Local)
                .FirstOrDefault();
            return best.Plays > 0 ? Song(best.Latest, best.Plays) : null;
        }

        // The Wrap's top five; the log's play of each gives the track (a saved period's counts stay the Wrap's).
        var songs = stats.TopTracks.Select(t => songByName.TryGetValue((t.Name, t.Subtitle), out var g)
                ? WithPlays(SongOf(g), t.Plays)
                : new RecapSong { Title = t.Name, Artist = t.Subtitle, ArtworkPath = t.ArtworkPath ?? LostCover(t.Subtitle, t.Name) ?? ArtistCover(Track.GetPrimaryArtist(t.Subtitle).Trim()), Plays = t.Plays })
            .ToList();

        // Artists: the Wrap's top five, with their time, first play and most played song.
        var byArtist = plays.Where(p => p.ArtistKey != null)
            .GroupBy(p => p.ArtistKey!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        RecapArtist ArtistOfEntry(string name, int count)
        {
            byArtist.TryGetValue(name, out var its);
            var top = its != null ? TopSongOf(its) : null;
            return new RecapArtist
            {
                Name = name,
                Plays = count,
                Minutes = its?.Sum(p => p.Minutes) ?? 0,
                FirstPlayed = artistFirst.TryGetValue(name, out var first) ? first : null,
                TopSong = top,
                ArtworkPath = top?.ArtworkPath ?? ArtistCover(name),
                ImagePath = ImageOf(artistImage, name),
            };
        }
        var artists = stats.TopArtists.Select(a => ArtistOfEntry(a.Name, a.Plays)).ToList();

        // Album: the Wrap's top album, found among the played albums by the Wrap's grouping.
        RecapAlbum? album = null;
        List<Play>? albumPlays = null;
        if (stats.TopAlbums.Count > 0)
        {
            var entry = stats.TopAlbums[0];
            var group = plays.Where(p => p.Track != null && Track.IsRealAlbumName(p.Track.Album))
                .GroupBy(p => p.Track!.AlbumId)
                .Where(g => string.Equals(g.First().Track!.Album, entry.Name, StringComparison.Ordinal))
                .OrderByDescending(g => g.Count() == entry.Plays).ThenByDescending(g => g.Count())
                .FirstOrDefault()?.ToList();
            albumPlays = group;
            var albumId = group?[0].Track!.AlbumId;
            album = new RecapAlbum
            {
                Name = entry.Name,
                Artist = entry.Subtitle,
                // The library's cover of the played album first: a saved year's figures keep the
                // path they were saved with, which a regrouped or re-added album no longer has.
                ArtworkPath = AlbumCoverOf(group) ?? entry.ArtworkPath ?? ArtistCover(Track.GetPrimaryArtist(entry.Subtitle).Trim()),
                Plays = entry.Plays,
                Minutes = group?.Sum(p => p.Minutes) ?? 0,
                SongsHeard = group?.Select(p => p.Track!.Id).Distinct().Count() ?? 0,
                SongCount = albumId is { } id ? tracksById.Values.Count(t => t.AlbumId == id) : 0,
                TopSong = group != null ? TopSongOf(group) : null,
            };
        }

        // Genres: the Wrap's, each shown with the cover of its most played song.
        var genres = stats.TopGenres.Select(g => new RecapGenre
        {
            Name = g.Name,
            Plays = g.Plays,
            Share = g.Share,
            ArtworkPath = TopSongOf(plays.Where(p => p.Track != null
                && Track.SplitGenres(p.Track.Genre).Contains(g.Name, StringComparer.OrdinalIgnoreCase)))?.ArtworkPath,
        }).ToList();

        // When: the peak hour and the song behind it.
        var hours = stats.PlaysByHour is { Length: 24 } h ? h : new int[24];
        var peak = hours.Max() > 0 ? Array.IndexOf(hours, hours.Max()) : -1;
        var peakSong = peak >= 0 ? TopSongOf(plays.Where(p => p.Local.Hour == peak)) : null;

        // Discoveries: the Wrap's count of new artists; the songs and the most played new artists
        // when the log reaches back before the period (the Wrap's condition for "new").
        int? newSongs = null;
        var newList = new List<RecapArtist>();
        if (reachesBack && stats.NewArtists is > 0)
        {
            newSongs = plays.Select(p => p.SongKey).Distinct(StringComparer.Ordinal).Count(k => !songsBefore.Contains(k));
            newList = byArtist.Where(a => !artistsBefore.Contains(a.Key))
                .OrderByDescending(a => a.Value.Count).ThenBy(a => a.Value[0].Local)
                .Take(ListCount)
                .Select(a => ArtistOfEntry(a.Key, a.Value.Count))
                .ToList();
        }

        // Sound quality: formats of the plays the library could place, and the most played hi-res album.
        var placed = plays.Where(p => p.Track != null).Select(p => p.Track!).ToList();
        var formats = new List<RecapFormat>();
        RecapHiRes? hiRes = null;
        Guid? hiResAlbum = null;
        if (placed.Count > 0)
        {
            var byFormat = placed.GroupBy(t => t.CodecShortName, StringComparer.OrdinalIgnoreCase)
                .Select(g => (Name: g.Key, Count: g.Count()))
                .OrderByDescending(g => g.Count).ToList();
            var named = byFormat.Where(f => f.Name.Length > 0).Take(ListCount).ToList();
            foreach (var f in named) formats.Add(new RecapFormat(f.Name, f.Count * 100.0 / placed.Count));
            var rest = placed.Count - named.Sum(f => f.Count);
            if (rest > 0) formats.Add(new RecapFormat(string.Empty, rest * 100.0 / placed.Count));
            var hi = placed.Where(t => t.IsHiResLossless).GroupBy(t => t.AlbumId).OrderByDescending(g => g.Count()).FirstOrDefault();
            if (hi != null)
            {
                hiResAlbum = hi.Key;
                var t = hi.GroupBy(x => x.Id).OrderByDescending(x => x.Count()).First().First();
                hiRes = new RecapHiRes(Track.IsRealAlbumName(t.Album) ? t.Album : t.Title, t.AlbumArtworkPath, t.QualityDetailLine);
            }
        }

        // Compared with before: the timeline bar with the most minutes and its song.
        var best = -1;
        for (var i = 0; i < stats.Timeline.Count; i++)
            if (stats.Timeline[i].Minutes > 0 && (best < 0 || stats.Timeline[i].Minutes > stats.Timeline[best].Minutes)) best = i;
        RecapSong? bestSong = null;
        if (best >= 0)
        {
            var from = stats.Timeline[best].Start;
            var to = best + 1 < stats.Timeline.Count ? stats.Timeline[best + 1].Start : DateTime.MaxValue;
            bestSong = TopSongOf(plays.Where(p => p.Local.Date >= from && p.Local.Date < to));
        }

        var first = plays.Count > 0 ? plays[0] : (Play?)null;
        var firstSong = first is { } f0 ? Song(f0, songGroups.First(g => g.Key == f0.SongKey).Plays) : null;

        var wall = new List<string>();
        void Wall(string? path)
        {
            if (!string.IsNullOrEmpty(path) && wall.Count < WallCount && !wall.Contains(path, StringComparer.OrdinalIgnoreCase)) wall.Add(path);
        }
        Wall(album?.ArtworkPath);
        foreach (var a in stats.TopAlbums) Wall(a.ArtworkPath);
        foreach (var s in songs) Wall(s.ArtworkPath);
        foreach (var g in genres) Wall(g.ArtworkPath);
        foreach (var g in songGroups.OrderByDescending(g => g.Plays)) { if (wall.Count >= WallCount) break; Wall(g.Latest.Track?.AlbumArtworkPath); }

        // ── Slides: the ones with something to show ──
        var top = songs.Count > 0 ? songs[0] : null;
        var albumCover = album?.ArtworkPath ?? top?.ArtworkPath;
        var slides = new List<RecapSlide>();
        void Add(RecapSlideKind kind, string? art, RecapClip? clip) =>
            slides.Add(new RecapSlide { Kind = kind, Duration = DurationOf(kind), ArtworkPath = art ?? albumCover, Clip = clip });

        // The songs: each starts on the slide it belongs to, never before. A slide's song is the
        // first of its subject that can play (a library file that is there: plays of songs removed
        // from the library have none); when none can, the slide keeps the song before it.
        RecapClip? carry = null;
        RecapClip? Pick(IEnumerable<RecapSong?> candidates)
        {
            foreach (var c in candidates)
            {
                if (c is not { FilePath: { Length: > 0 } path }) continue;
                bool there;
                try { there = fileExists?.Invoke(path) ?? true; }
                catch { there = false; }
                if (!there) continue;
                var clip = Clip(c)!;
                // The song already playing carries on (no restart at its start offset).
                return carry != null && carry.SameSong(clip) ? carry : clip;
            }
            return carry;
        }
        void AddSong(RecapSlideKind kind, string? art, IEnumerable<RecapSong?> candidates)
        {
            carry = Pick(candidates);
            Add(kind, art, carry);
        }
        // Candidates only have to play: no cover is looked for (a lookup per song of the period
        // would ask about hundreds the story never shows).
        RecapSong Candidate(Play p, int count) => SongWith(p, count, p.Track?.AlbumArtworkPath);
        IEnumerable<RecapSong> RankedOf(IEnumerable<Play> subset) => subset
            .GroupBy(p => p.SongKey, StringComparer.Ordinal)
            .Select(g => (Plays: g.Count(), Latest: g.MaxBy(p => p.Local)))
            .OrderByDescending(g => g.Plays).ThenByDescending(g => g.Latest.Local)
            .Select(g => Candidate(g.Latest, g.Plays));
        IEnumerable<RecapSong> ArtistSongs(RecapArtist a) =>
            byArtist.TryGetValue(a.Name, out var its) ? RankedOf(its) : Enumerable.Empty<RecapSong>();
        IEnumerable<RecapSong?> Lead(RecapSong? first, IEnumerable<RecapSong?> rest) => rest.Prepend(first);
        IEnumerable<RecapSong> InPlayOrder() => plays
            .GroupBy(p => p.SongKey, StringComparer.Ordinal)
            .Select(g => Candidate(g.First(), g.Count()));

        // Opening and time listened: the period's first song (time listened names it), else the next played.
        var opening = Lead(firstSong, InPlayOrder()).ToList();
        AddSong(RecapSlideKind.Opening, albumCover, opening);
        AddSong(RecapSlideKind.Minutes, firstSong?.ArtworkPath, opening);
        // When: the song the slide shows (the peak hour's most played).
        if (peak >= 0) AddSong(RecapSlideKind.When, peakSong?.ArtworkPath ?? top?.ArtworkPath,
            Lead(peakSong, RankedOf(plays.Where(p => p.Local.Hour == peak))));
        // Top genres: the top genre's most played song.
        if (genres.Count > 0) AddSong(RecapSlideKind.Genres, genres[0].ArtworkPath,
            RankedOf(plays.Where(p => p.Track != null
                && Track.SplitGenres(p.Track.Genre).Contains(genres[0].Name, StringComparer.OrdinalIgnoreCase))));
        // Artists #5 to #2: the #2 artist's most played song.
        if (artists.Count >= 2) AddSong(RecapSlideKind.Artists, artists[1].ImagePath ?? artists[1].ArtworkPath,
            Lead(artists[1].TopSong, ArtistSongs(artists[1])));
        // The #1 artist: their most played song (the slide names it).
        if (artists.Count >= 1) AddSong(RecapSlideKind.TopArtist, artists[0].ImagePath ?? artists[0].ArtworkPath,
            Lead(artists[0].TopSong, ArtistSongs(artists[0])));
        // Top songs: the #1 song, else the next of the list.
        if (songs.Count > 0) AddSong(RecapSlideKind.Songs, top!.ArtworkPath, songs);
        // Top album: its most played song.
        if (album != null) AddSong(RecapSlideKind.Album, album.ArtworkPath,
            Lead(album.TopSong, albumPlays != null ? RankedOf(albumPlays) : Enumerable.Empty<RecapSong>()));
        // Discoveries: the first new artist's song (the slide shows them), then the next new artists'.
        if (!period.IsAllTime && stats.NewArtists is > 0 && newList.Count > 0)
            AddSong(RecapSlideKind.Discoveries, newList[0].ImagePath ?? newList[0].ArtworkPath,
                newList.SelectMany(a => Lead(a.TopSong, ArtistSongs(a))));
        // Sound quality: the hi-res album's most played song, then any hi-res song.
        if (formats.Count > 0) AddSong(RecapSlideKind.Quality, hiRes?.ArtworkPath,
            hiResAlbum is { } hiId
                ? RankedOf(plays.Where(p => p.Track?.AlbumId == hiId && p.Track.IsHiResLossless))
                    .Concat(RankedOf(plays.Where(p => p.Track?.IsHiResLossless == true)))
                : Enumerable.Empty<RecapSong>());
        // Compared with before: the song carries on and fades out over the slide's end.
        if (!period.IsAllTime && stats.Previous is { Minutes: > 0 })
            Add(RecapSlideKind.Compare, bestSong?.ArtworkPath, carry == null ? null : carry with { FadeOut = true });
        Add(RecapSlideKind.End, albumCover, null);

        return new RecapStory
        {
            Period = period,
            FirstDay = firstDay,
            LastDay = lastDay,
            IsRunning = running,
            Stats = stats,
            IsEnough = true,
            FirstSong = firstSong,
            FirstSongAt = first?.Local,
            PeakHour = peak,
            PeakHourSong = peakSong,
            Artists = artists,
            Songs = songs,
            Album = album,
            Genres = genres,
            NewArtists = period.IsAllTime ? null : stats.NewArtists,
            NewSongs = period.IsAllTime ? null : newSongs,
            NewArtistList = newList,
            Formats = formats,
            HiRes = hiRes,
            BestBucket = best,
            BestBucketSong = bestSong,
            Wall = wall,
            Slides = slides,
        };
    }

    /// <summary>The Wrap's key for a song: a library track by its id, a play the library can't
    /// place by its name.</summary>
    private static string SongKey(Track? track, PlayHistoryEvent e) => track != null
        ? track.Id.ToString("N")
        : "~" + WrapStatsBuilder.Normalize(e.Title) + "\u001f" + WrapStatsBuilder.Normalize(e.Artist);

    private static string Title(Play p) => p.Track?.Title ?? p.Event.Title;
    private static string ArtistOf(Play p) => p.Track?.Artist ?? p.Event.Artist;

    private static RecapSong SongWith(Play p, int plays, string? artwork) => new()
    {
        TrackId = p.Track?.Id ?? p.Event.TrackId,
        Title = Title(p),
        Artist = ArtistOf(p),
        ArtworkPath = artwork,
        FilePath = p.Track?.FilePath,
        Length = p.Track?.Duration ?? TimeSpan.Zero,
        Plays = plays,
    };

    /// <summary>The cover most of a played album's plays show (null: none of them has one).</summary>
    private static string? AlbumCoverOf(List<Play>? group) => group?
        .Select(p => p.Track?.AlbumArtworkPath)
        .Where(path => !string.IsNullOrEmpty(path))
        .GroupBy(path => path!, StringComparer.OrdinalIgnoreCase)
        .OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal)
        .Select(g => g.Key)
        .FirstOrDefault();

    /// <summary>Per artist (the Wrap's primary-artist name), the cover to stand in for a song the
    /// library can't place: the one the artist's placed plays in the period show most, else the
    /// one most of the artist's library songs carry.</summary>
    private static Dictionary<string, string> ArtistCovers(IReadOnlyDictionary<Guid, Track> tracksById, List<Play> plays)
    {
        var score = new Dictionary<string, Dictionary<string, (int Plays, int Songs)>>(StringComparer.OrdinalIgnoreCase);
        void Add(string artist, string? path, int playCount, int songCount)
        {
            artist = artist.Trim();
            if (artist.Length == 0 || string.IsNullOrEmpty(path)) return;
            if (!score.TryGetValue(artist, out var covers))
                score[artist] = covers = new Dictionary<string, (int, int)>(StringComparer.OrdinalIgnoreCase);
            covers.TryGetValue(path, out var s);
            covers[path] = (s.Plays + playCount, s.Songs + songCount);
        }
        foreach (var t in tracksById.Values) Add(t.PrimaryArtist, t.AlbumArtworkPath, 0, 1);
        foreach (var p in plays)
            if (p.Track != null && p.ArtistKey != null) Add(p.ArtistKey, p.Track.AlbumArtworkPath, 1, 0);
        return score.ToDictionary(a => a.Key, a => a.Value
            .OrderByDescending(c => c.Value.Plays).ThenByDescending(c => c.Value.Songs).ThenBy(c => c.Key, StringComparer.Ordinal)
            .First().Key, StringComparer.OrdinalIgnoreCase);
    }

    private static RecapSong WithPlays(RecapSong s, int plays) => new()
    {
        TrackId = s.TrackId, Title = s.Title, Artist = s.Artist, ArtworkPath = s.ArtworkPath,
        FilePath = s.FilePath, Length = s.Length, Plays = plays,
    };

    private static RecapClip? Clip(RecapSong? song) => song == null ? null
        : new RecapClip(song.TrackId, song.Title, song.Artist, song.FilePath,
            TimeSpan.FromTicks((long)(song.Length.Ticks * ClipStartShare)));

    private static string? ImageOf(Func<string, string?>? lookup, string name)
    {
        if (lookup == null) return null;
        try { return lookup(name); }
        catch { return null; }
    }
}

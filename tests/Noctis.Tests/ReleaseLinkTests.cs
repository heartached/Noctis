using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Discord (Halil, 12-13) "Link Duplicates / Save Space": the same song on different releases
/// (single, album, deluxe, compilation) keeps one file, the best, and every release lists it
/// (AlbumSongLink). The matcher's rules, the keep choice, the last-own-file rule, the view
/// model's Apply and the service's trash-then-link order.
/// </summary>
public class ReleaseLinkTests
{
    private static Track Song(string album, string title, int seconds = 200, string codec = "FLAC", int kbps = 900,
        int rate = 44100, int bits = 16, long size = 30_000_000, int year = 2020, int number = 1, int disc = 1,
        string artist = "OsamaSon", bool isExplicit = false, string? path = null)
    {
        var ext = codec == "FLAC" ? ".flac" : ".mp3";
        return new Track
        {
            Id = Guid.NewGuid(),
            Title = title,
            Artist = artist,
            AlbumArtist = artist,
            Album = album,
            AlbumId = Track.ComputeAlbumId(artist, album),
            Duration = TimeSpan.FromSeconds(seconds),
            FilePath = path ?? $@"C:\Music\{artist}\{album}\{number:00} {title}{ext}",
            Codec = codec,
            Bitrate = kbps,
            SampleRate = rate,
            BitsPerSample = codec == "FLAC" ? bits : 0,
            FileSize = size,
            Year = year,
            TrackNumber = number,
            DiscNumber = disc,
            IsExplicit = isExplicit,
        };
    }

    private static Album AlbumOf(params Track[] tracks) => new()
    {
        Id = tracks[0].AlbumId,
        Name = tracks[0].Album,
        Artist = tracks[0].AlbumArtist,
        Year = tracks[0].Year,
        Tracks = tracks.ToList(),
        TrackCount = tracks.Length,
    };

    private static Dictionary<Guid, Album> Index(params Album[] albums) => albums.ToDictionary(a => a.Id);

    private static ReleaseLinkScan Find(params Album[] albums)
        => ReleaseLinkMatcher.Find(albums.SelectMany(a => a.Tracks), Index(albums));

    // ── The matcher ─────────────────────────────────────────────────────────

    [Fact]
    public void TheSameSongOnTwoReleases_Pairs_AndTheBestCopyStays()
    {
        var single = Song("Blonde - Single", "Blonde", codec: "MP3", kbps: 320, size: 7_000_000, year: 2021);
        var albumCopy = Song("Flex Musix", "Blonde", seconds: 201, year: 2021);
        var other = Song("Flex Musix", "Other", number: 2);

        var scan = Find(AlbumOf(single), AlbumOf(albumCopy, other));

        var song = Assert.Single(scan.Songs);
        Assert.Same(albumCopy, song.Keep);        // lossless beats a 320 kbps MP3, whatever the release
        Assert.Same(single, Assert.Single(song.Others));
    }

    [Theory]
    [InlineData("Blonde (Live)")]
    [InlineData("Blonde (Remastered 2011)")]
    [InlineData("Blonde (Instrumental)")]
    [InlineData("Blonde - Live")]
    public void AnotherVersionsTitle_IsAnotherSong(string version)
    {
        var a = Song("Flex Musix", "Blonde");
        var b = Song("FLXTRA", version);
        Assert.Empty(Find(AlbumOf(a), AlbumOf(b)).Songs);
    }

    [Fact]
    public void ArtistAndTitle_AreComparedAsFindDuplicatesDoes()
    {
        var a = Song("Flex Musix", "Blonde!", artist: "OsamaSon");
        var b = Song("FLXTRA", "blonde", artist: "OsamaSon feat. Someone");
        var c = Song("Hits", "Blonde", artist: "Somebody Else");
        var scan = Find(AlbumOf(a), AlbumOf(b), AlbumOf(c));
        var song = Assert.Single(scan.Songs);
        Assert.Equal(new[] { a.Id, b.Id }.OrderBy(x => x), new[] { song.Keep.Id }.Concat(song.Others.Select(t => t.Id)).OrderBy(x => x));
    }

    [Fact]
    public void Lengths_MustBeKnownAndWithinTwoSeconds_OfTheClustersShortest()
    {
        // 3 s apart: different recordings.
        Assert.Empty(Find(AlbumOf(Song("A", "Song", seconds: 200)), AlbumOf(Song("B", "Song", seconds: 203))).Songs);
        // An unknown length never matches.
        Assert.Empty(Find(AlbumOf(Song("A", "Song", seconds: 0)), AlbumOf(Song("B", "Song", seconds: 0))).Songs);

        // A chain of small steps (200, 202, 204) does not merge 200 with 204.
        var x = Song("A", "Song", seconds: 200);
        var y = Song("B", "Song", seconds: 202);
        var z = Song("C", "Song", seconds: 204);
        var song = Assert.Single(Find(AlbumOf(x), AlbumOf(y), AlbumOf(z)).Songs);
        var ids = new[] { song.Keep.Id }.Concat(song.Others.Select(t => t.Id)).ToHashSet();
        Assert.Equal(new HashSet<Guid> { x.Id, y.Id }, ids);
    }

    [Fact]
    public void CopiesOnOneRelease_AreTheDuplicatesModes_NotLinked()
    {
        var flac = Song("Flex Musix", "Blonde");
        var mp3 = Song("Flex Musix", "Blonde", codec: "MP3", kbps: 320, number: 9);
        Assert.Empty(Find(AlbumOf(flac, mp3)).Songs);

        // A release holding the song twice is left out; two other releases still pair.
        var single = Song("Blonde - Single", "Blonde", codec: "MP3", kbps: 320);
        var hits = Song("Hits", "Blonde", codec: "MP3", kbps: 256);
        var song = Assert.Single(Find(AlbumOf(flac, mp3), AlbumOf(single), AlbumOf(hits)).Songs);
        Assert.Same(single, song.Keep);
        Assert.Same(hits, Assert.Single(song.Others));
    }

    [Fact]
    public void AnExplicitCopy_NeverPairsWithACleanRelease()
    {
        var dirty = Song("Flex Musix", "Blonde", isExplicit: true);
        var clean = Song("Flex Musix (Clean)", "Blonde");
        Assert.Empty(Find(AlbumOf(dirty), AlbumOf(clean)).Songs);

        var dirty2 = Song("FLXTRA", "Blonde", isExplicit: true, codec: "MP3", kbps: 320);
        var song = Assert.Single(Find(AlbumOf(dirty), AlbumOf(clean), AlbumOf(dirty2)).Songs);
        Assert.Same(dirty, song.Keep);
        Assert.Same(dirty2, Assert.Single(song.Others));
    }

    [Fact]
    public void StreamedSongs_AreNotLocalCopies()
    {
        var local = Song("Flex Musix", "Blonde");
        var remote = Song("FLXTRA", "Blonde");
        remote.SourceType = SourceType.Navidrome;
        Assert.Empty(ReleaseLinkMatcher.Find(new[] { local, remote }).Songs);
    }

    // ── Which copy stays ────────────────────────────────────────────────────

    [Fact]
    public void Keep_QualityFirst_LosslessThenDepthRateBitrate()
    {
        var cd = Song("Album", "Song", bits: 16, rate: 44100, kbps: 1000, year: 2000);
        var hiRes = Song("Deluxe", "Song", bits: 24, rate: 96000, kbps: 3000, year: 2024);
        var mp3 = Song("Single", "Song", codec: "MP3", kbps: 320, year: 1999);
        var song = Assert.Single(Find(AlbumOf(cd), AlbumOf(hiRes), AlbumOf(mp3)).Songs);
        Assert.Same(hiRes, song.Keep);
        Assert.Equal(2, song.Others.Count);   // three releases: one stays, both others link to it
    }

    [Fact]
    public void Keep_OnEqualQuality_TheEarlierRelease_ThenTheOneWithFewerSongs()
    {
        // Same audio. The 2019 single beats the 2021 deluxe.
        var single = Song("Blonde - Single", "Blonde", year: 2019, size: 30_000_100);
        var deluxe = Song("FLXTRA", "Blonde", year: 2021, number: 7);
        var song = Assert.Single(Find(AlbumOf(single), AlbumOf(deluxe, Song("FLXTRA", "Bonus", year: 2021, number: 1))).Songs);
        Assert.Same(single, song.Keep);

        // Same year: the release with fewer own songs keeps the file (the original, not the compilation).
        var album = Song("Flex Musix", "Blonde", year: 2021);
        var comp = Song("Hits", "Blonde", year: 2021, number: 3);
        var albumRelease = AlbumOf(album, Song("Flex Musix", "Two", year: 2021, number: 2));
        var compRelease = AlbumOf(comp, Song("Hits", "A", year: 2021), Song("Hits", "B", year: 2021, number: 2));
        song = Assert.Single(Find(albumRelease, compRelease).Songs);
        Assert.Same(album, song.Keep);

        // An unknown year sorts after a known one.
        var dated = Song("Dated", "X", year: 2010);
        var undated = Song("Undated", "X", year: 0);
        song = Assert.Single(Find(AlbumOf(undated), AlbumOf(dated)).Songs);
        Assert.Same(dated, song.Keep);
    }

    [Fact]
    public void Keep_OnATie_IsStable_WhateverTheInputOrder()
    {
        var a = Song("Alpha", "Song");
        var b = Song("Beta", "Song");
        var one = Assert.Single(ReleaseLinkMatcher.Find(new[] { a, b }).Songs);
        var two = Assert.Single(ReleaseLinkMatcher.Find(new[] { b, a }).Songs);
        Assert.Same(one.Keep, two.Keep);
        Assert.Same(a, one.Keep); // by release name
    }

    [Fact]
    public void AReleaseThatAlreadyListsTheKeptCopy_IsSkipped()
    {
        var album = Song("Flex Musix", "Blonde");
        var hits = Song("Hits", "Blonde", codec: "MP3", kbps: 320);
        var deluxe = Song("FLXTRA", "Blonde", codec: "MP3", kbps: 256);
        var hitsRelease = AlbumOf(hits);
        hitsRelease.EditionTracks = new List<Track> { hits, album }; // already lists the album's copy
        var song = Assert.Single(Find(AlbumOf(album), hitsRelease, AlbumOf(deluxe)).Songs);
        Assert.Same(album, song.Keep);
        Assert.Same(deluxe, Assert.Single(song.Others));
    }

    // ── The last own file ───────────────────────────────────────────────────

    [Fact]
    public void AReleaseEmpties_OnlyWhenEveryOwnFileGoes()
    {
        var single = AlbumOf(Song("Blonde - Single", "Blonde"));
        var deluxe = AlbumOf(Song("FLXTRA", "Blonde"), Song("FLXTRA", "Bonus", number: 2));
        var two = AlbumOf(Song("Two", "A"), Song("Two", "B", number: 2));
        var facts = Find(single, deluxe, two).Releases;

        Assert.Equal(new HashSet<Guid> { single.Id }, ReleaseLinkMatcher.EmptiedReleases(new[] { single.Tracks[0], deluxe.Tracks[0] }, facts));
        Assert.Empty(ReleaseLinkMatcher.EmptiedReleases(new[] { two.Tracks[0] }, facts));
        // All of a release's songs at once: it empties (the whole set, not row by row).
        Assert.Equal(new HashSet<Guid> { two.Id }, ReleaseLinkMatcher.EmptiedReleases(two.Tracks, facts));
    }

    // ── The view model ──────────────────────────────────────────────────────

    private sealed class LinkStub(ReleaseLinkScan scan) : IDuplicateFinderService
    {
        public List<(List<Guid> Ids, Dictionary<Guid, Guid> Kept, bool Lyrics)> Calls { get; } = new();
        public int Scans { get; private set; }
        public Task<IReadOnlyList<DuplicateGroup>> FindAsync(int durationToleranceSeconds = DuplicateMatcher.DefaultDurationToleranceSeconds,
            CancellationToken ct = default) => Task.FromResult<IReadOnlyList<DuplicateGroup>>(Array.Empty<DuplicateGroup>());
        public Task<ReleaseLinkScan> FindReleaseCopiesAsync(CancellationToken ct = default) { Scans++; return Task.FromResult(scan); }
        public Task<int> DeleteAsync(IReadOnlyList<Guid> trackIds, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<DeleteLinkResult> DeleteAndLinkAsync(IReadOnlyList<Guid> trackIds, IReadOnlyDictionary<Guid, Guid> keptCopyOf,
            bool moveLyrics, bool carryExplicit = false, CancellationToken ct = default)
        {
            Calls.Add((trackIds.ToList(), keptCopyOf.ToDictionary(kv => kv.Key, kv => kv.Value), moveLyrics));
            return Task.FromResult(new DeleteLinkResult(trackIds.Count, trackIds.Count, 446L * 1_048_576));
        }
    }

    /// <summary>Flex Musix (2 songs, FLAC) ↔ FLXTRA (MP3 copies of both + a bonus), and a single
    /// whose only song is on Flex Musix too.</summary>
    private static (ReleaseLinkScan Scan, Track[] Flex, Track[] Flxtra, Track Single) Library()
    {
        var flex = new[] { Song("Flex Musix", "Blonde", year: 2021), Song("Flex Musix", "Rocky", year: 2021, number: 2) };
        var flxtra = new[]
        {
            Song("FLXTRA", "Bonus", codec: "MP3", kbps: 320, year: 2022, number: 1),
            Song("FLXTRA", "Blonde", codec: "MP3", kbps: 320, size: 7_000_000, year: 2022, number: 7),
            Song("FLXTRA", "Rocky", codec: "MP3", kbps: 320, size: 8_000_000, year: 2022, number: 8),
        };
        var single = Song("Rocky - Single", "Rocky", codec: "MP3", kbps: 256, size: 6_000_000, year: 2022);
        return (Find(AlbumOf(flex), AlbumOf(flxtra), AlbumOf(single)), flex, flxtra, single);
    }

    [Fact]
    public void Scan_GroupsByPairOfReleases_AndTicksTheLastOwnFileToo()
    {
        var (scan, flex, flxtra, single) = Library();
        var vm = new DuplicateFinderViewModel(new LinkStub(scan)) { IsLinkMode = true };

        Assert.True(vm.HasGroups);
        Assert.Equal(2, vm.LinkPairs.Count);
        var deluxe = vm.LinkPairs.Single(p => p.GoneRelease == "FLXTRA");
        Assert.Equal("Flex Musix", deluxe.KeptRelease);
        Assert.Equal("2 songs · 14.3 MB", deluxe.CountText);
        Assert.All(deluxe.Rows, r => Assert.True(r.Link));
        Assert.All(deluxe.Rows, r => Assert.False(r.HasNote));
        var blonde = deluxe.Rows.Single(r => r.TrackId == flxtra[1].Id);
        Assert.Equal("MP3 · 320 kbps · 6.7 MB", blonde.RemovedQuality);
        Assert.Equal("FLAC · 900 kbps · 28.6 MB", blonde.KeptQuality);

        // The single's only file (Discord 12-17): the single stays listed, playing the album's
        // copy, so the row starts ticked like the others, with no note.
        var singleRow = Assert.Single(vm.LinkPairs.Single(p => p.GoneRelease == "Rocky - Single").Rows);
        Assert.True(singleRow.Link);
        Assert.False(singleRow.HasNote);

        Assert.Equal(3, vm.SelectedCount);
        Assert.Equal("3 songs · frees 20.0 MB", vm.LinkSummary);
        Assert.Equal(vm.LinkPairs.Count + vm.LinkPairs.Sum(p => p.Rows.Count), vm.Entries.Count);

        singleRow.Link = false;
        Assert.Equal(2, vm.SelectedCount);
    }

    /// <summary>Discord (Halil, 12-17). Rocky is on three releases: swapping Flex Musix and FLXTRA
    /// must not leave the single linked to the Flex Musix file that goes now.</summary>
    [Fact]
    public void Swap_KeepsTheOtherFiles_AndAThirdReleaseFollowsTheFileThatStays()
    {
        var (scan, flex, flxtra, single) = Library();
        var vm = new DuplicateFinderViewModel(new LinkStub(scan)) { IsLinkMode = true };
        vm.LinkPairs.Single(p => p.GoneRelease == "Rocky - Single").Rows.Single().Link = true;
        var deluxe = vm.LinkPairs.Single(p => p.GoneRelease == "FLXTRA");
        deluxe.Rows[0].Link = false;

        vm.SwapPairCommand.Execute(deluxe);

        Assert.Equal("FLXTRA", deluxe.KeptRelease);
        Assert.Equal("Flex Musix", deluxe.GoneRelease);
        Assert.Equal("2 songs · 57.2 MB", deluxe.CountText);
        Assert.False(deluxe.Rows[0].Link); // the ticks stay
        var rows = vm.LinkPairs.SelectMany(p => p.Rows).ToList();
        Assert.Equal(3, rows.Count);
        Assert.Empty(rows.Select(r => r.KeptId).Intersect(rows.Select(r => r.TrackId))); // nothing links to a file that goes
        var third = vm.LinkPairs.Single(p => p.GoneRelease == "Rocky - Single");
        Assert.Equal("FLXTRA", third.KeptRelease);
        Assert.Equal(flxtra[2].Id, third.Rows.Single().KeptId);
        Assert.True(third.Rows.Single().Link);
        Assert.Equal(vm.LinkPairs.Count + rows.Count, vm.Entries.Count);
        Assert.All(vm.LinkPairs, p => Assert.True(p.Rows[^1].IsLast));

        vm.SwapPairCommand.Execute(deluxe);
        rows = vm.LinkPairs.SelectMany(p => p.Rows).ToList();
        Assert.Equal(new HashSet<Guid> { flxtra[1].Id, flxtra[2].Id, single.Id }, rows.Select(r => r.TrackId).ToHashSet());
        Assert.Equal(new HashSet<Guid> { flex[0].Id, flex[1].Id }, rows.Select(r => r.KeptId).ToHashSet());
    }

    [Fact]
    public void ALiveRelease_StartsUnticked_WithANote()
    {
        var studio = Song("Flex Musix", "Blonde");
        var live = Song("Live in Paris", "Blonde", codec: "MP3", kbps: 320);
        live.ReleaseType = ReleaseType.Live;
        live.ReleaseTypeFromTag = true;
        var scan = Find(AlbumOf(studio), AlbumOf(live, Song("Live in Paris", "Other", number: 2)));
        var vm = new DuplicateFinderViewModel(new LinkStub(scan)) { IsLinkMode = true };
        var row = vm.LinkPairs.Single().Rows.Single();
        Assert.False(row.Link);
        Assert.Equal("Live release: songs may run into each other", row.Note);
    }

    [Fact]
    public async Task Apply_AsksFirst_ThenTrashesAndLinksTheTicked_AndRepointsPlaylists()
    {
        var (scan, flex, flxtra, single) = Library();
        var service = new LinkStub(scan);
        string? asked = null;
        var vm = new DuplicateFinderViewModel(service) { IsLinkMode = true };
        vm.Confirm = q => { asked = q; return Task.FromResult(true); };
        IReadOnlyDictionary<Guid, Guid>? repointed = null;
        vm.RepointPlaylists = map => { repointed = map; return Task.CompletedTask; };
        // The single's only file is ticked too: the question says it stays listed.
        Assert.True(vm.LinkPairs.SelectMany(p => p.Rows).Single(r => r.TrackId == single.Id).Link);

        await vm.LinkSelectedCommand.ExecuteAsync(null);

        Assert.NotNull(asked);
        Assert.Contains("3 files", asked);
        Assert.Contains("The songs stay listed on both releases", asked);
        Assert.Contains("Rocky - Single keeps no file of its own: it stays listed and plays the kept copy.", asked);
        Assert.DoesNotContain("no longer", asked);
        var call = Assert.Single(service.Calls);
        Assert.True(call.Lyrics);
        Assert.Equal(new HashSet<Guid> { flxtra[1].Id, flxtra[2].Id, single.Id }, call.Ids.ToHashSet());
        Assert.Equal(flex[0].Id, call.Kept[flxtra[1].Id]);
        Assert.Equal(flex[1].Id, call.Kept[flxtra[2].Id]);
        Assert.Equal(flex[1].Id, call.Kept[single.Id]);
        Assert.Equal(call.Kept, repointed!.ToDictionary(kv => kv.Key, kv => kv.Value));
        Assert.Equal("Linked 3 songs, freed 446.0 MB", vm.ResultMessage);
        Assert.Equal(2, service.Scans); // rescanned after
    }

    [Fact]
    public async Task Apply_Declined_TouchesNothing()
    {
        var (scan, _, _, _) = Library();
        var service = new LinkStub(scan);
        var vm = new DuplicateFinderViewModel(service) { IsLinkMode = true };
        vm.Confirm = _ => Task.FromResult(false);
        await vm.LinkSelectedCommand.ExecuteAsync(null);
        Assert.Empty(service.Calls);
    }

    [Fact]
    public void TheDialogOpensInTheDuplicatesMode_AndEachModeScansWhenFirstShown()
    {
        var (scan, _, _, _) = Library();
        var service = new LinkStub(scan);
        var vm = new DuplicateFinderViewModel(service);
        Assert.True(vm.IsDuplicatesMode);
        Assert.False(vm.IsLinkMode);
        Assert.Equal(0, service.Scans);
        Assert.Equal("No duplicates found", vm.ListMessage);

        vm.IsLinkMode = true;
        Assert.Equal(1, service.Scans);
        Assert.False(vm.IsDuplicatesMode);
        Assert.Equal(3, vm.SelectedCount);  // the single's only file too (Discord 12-17)

        vm.IsDuplicatesMode = true;  // back: its list, its count, no new scan
        Assert.Equal(0, vm.SelectedCount);
        Assert.False(vm.HasGroups);
        vm.IsLinkMode = true;
        Assert.Equal(1, service.Scans);
    }

    /// <summary>The plain mode's adjacent bug: "Album" and "Album (Deluxe Edition)" group as one
    /// song, and the deluxe's copy was deleted plainly, so the deluxe lost the song. Its delete now
    /// hands the kept copy on, so the service links the deluxe to it.</summary>
    [Fact]
    public async Task DuplicatesMode_HandsTheKeptCopyOn_ForEveryDeletedCopy()
    {
        var standard = Song("Album", "Song");
        var deluxe = Song("Album (Deluxe Edition)", "Song", codec: "MP3", kbps: 320);
        Assert.Single(DuplicateMatcher.FindDuplicates(new[] { standard, deluxe })); // still one group
        var service = new GroupStub(new[] { new DuplicateGroup(new[] { standard, deluxe }, standard.Id) });
        var vm = new DuplicateFinderViewModel(service) { Confirm = _ => Task.FromResult(true), RepointPlaylists = _ => Task.CompletedTask };

        await vm.DeleteSelectedCommand.ExecuteAsync(null);

        var call = Assert.Single(service.Calls);
        Assert.False(call.Lyrics);
        Assert.Equal(new[] { deluxe.Id }, call.Ids);
        Assert.Equal(standard.Id, call.Kept[deluxe.Id]);
    }

    private sealed class GroupStub(IReadOnlyList<DuplicateGroup> groups) : IDuplicateFinderService
    {
        public List<(List<Guid> Ids, Dictionary<Guid, Guid> Kept, bool Lyrics)> Calls { get; } = new();
        public Task<IReadOnlyList<DuplicateGroup>> FindAsync(int durationToleranceSeconds = DuplicateMatcher.DefaultDurationToleranceSeconds,
            CancellationToken ct = default) => Task.FromResult(groups);
        public Task<int> DeleteAsync(IReadOnlyList<Guid> trackIds, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<DeleteLinkResult> DeleteAndLinkAsync(IReadOnlyList<Guid> trackIds, IReadOnlyDictionary<Guid, Guid> keptCopyOf,
            bool moveLyrics, bool carryExplicit = false, CancellationToken ct = default)
        {
            Calls.Add((trackIds.ToList(), keptCopyOf.ToDictionary(kv => kv.Key, kv => kv.Value), moveLyrics));
            return Task.FromResult(new DeleteLinkResult(trackIds.Count, 0, 0));
        }
    }

    // ── The service: trash, then one link call ──────────────────────────────

    /// <summary>The fake library, with the calls this service makes recorded.</summary>
    public class LibraryRecorder : DispatchProxy
    {
        internal FakeLibraryService Inner = null!;
        internal List<Album> AlbumList = new();
        internal List<List<AlbumSongLink>> LinkCalls = new();
        internal List<List<Guid>> RemoveCalls = new();
        internal List<Track> SavedUserState = new();
        internal List<AlbumSongLink> SongLinks = new();
        /// <summary>The library's songs when LinkAlbumSongsAsync was called.</summary>
        internal List<Guid>? TracksAtLink;

        internal static (ILibraryService Library, LibraryRecorder Recorder) Over(FakeLibraryService inner)
        {
            var proxy = Create<ILibraryService, LibraryRecorder>();
            var rec = (LibraryRecorder)(object)proxy;
            rec.Inner = inner;
            return (proxy, rec);
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            switch (method!.Name)
            {
                case "get_Albums":
                    return AlbumList;
                case "get_AlbumSongLinks":
                    return SongLinks;
                case nameof(ILibraryService.LinkAlbumSongsAsync):
                    LinkCalls.Add(((IReadOnlyList<AlbumSongLink>)args![0]!).ToList());
                    TracksAtLink = Inner.TrackList.Select(t => t.Id).ToList();
                    return Task.CompletedTask;
                case nameof(ILibraryService.RemoveTracksAsync):
                    var ids = ((IEnumerable<Guid>)args![0]!).ToList();
                    RemoveCalls.Add(ids);
                    Inner.TrackList.RemoveAll(t => ids.Contains(t.Id));
                    return Task.CompletedTask;
                case nameof(ILibraryService.SaveTrackUserStateAsync):
                    SavedUserState.AddRange((IReadOnlyCollection<Track>)args![0]!);
                    return Task.CompletedTask;
            }
            try { return method.Invoke(Inner, args); }
            catch (TargetInvocationException ex) { throw ex.InnerException!; }
        }
    }

    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "noctis-releaselink-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static Track OnDisk(string dir, string album, string title, int number, string codec = "FLAC", long size = 1000)
    {
        var folder = Path.Combine(dir, album);
        Directory.CreateDirectory(folder);
        var t = Song(album, title, codec: codec, number: number, size: size,
            path: Path.Combine(folder, $"{number:00} {title}{(codec == "FLAC" ? ".flac" : ".mp3")}"));
        File.WriteAllText(t.FilePath, "audio");
        return t;
    }

    [Fact]
    public async Task Service_TrashesFirst_ThenLinksEachReleaseThatHadACopy_OnceAtItsPlace()
    {
        var dir = TempDir();
        try
        {
            var kept = OnDisk(dir, "Flex Musix", "Blonde", 1);
            var keptOther = OnDisk(dir, "Flex Musix", "Rocky", 2);
            var gone = OnDisk(dir, "FLXTRA", "Blonde", 7, codec: "MP3", size: 7_000_000);
            gone.DiscNumber = 2;
            var refused = OnDisk(dir, "FLXTRA", "Rocky", 8, codec: "MP3");
            var bonus = OnDisk(dir, "FLXTRA", "Bonus", 1, codec: "MP3");
            // A compilation that lists FLXTRA's Blonde through a song link, as its 3rd song.
            var hitsOwn = OnDisk(dir, "Hits", "First", 1);
            var hits = AlbumOf(hitsOwn);
            hits.LinkedTracks = new List<Track> { gone };
            hits.EditionPlaces = new Dictionary<Guid, (int, int)> { [gone.Id] = (1, 3) };
            hits.EditionTracks = new List<Track> { hitsOwn, gone };

            gone.IsFavorite = true;
            var favouredAt = new DateTime(2025, 1, 2, 3, 4, 5, DateTimeKind.Utc);
            gone.FavoritedAt = favouredAt;
            File.WriteAllText(Path.ChangeExtension(gone.FilePath, ".lrc"), "[00:01.00]words");

            var fake = new FakeLibraryService();
            fake.TrackList.AddRange(new[] { kept, keptOther, gone, refused, bonus, hitsOwn });
            var (library, rec) = LibraryRecorder.Over(fake);
            rec.AlbumList.AddRange(new[] { AlbumOf(kept, keptOther), AlbumOf(bonus, gone, refused), hits });
            var service = new DuplicateFinderService(library, (string path, out bool declined) =>
            {
                declined = false;
                if (path == refused.FilePath) return false;   // the trash refuses this one
                File.Delete(path);
                return true;
            });

            var result = await service.DeleteAndLinkAsync(new[] { gone.Id, refused.Id },
                new Dictionary<Guid, Guid> { [gone.Id] = kept.Id, [refused.Id] = keptOther.Id }, moveLyrics: true);

            Assert.Equal(new DeleteLinkResult(1, 1, 7_000_000), result);
            Assert.Equal(new[] { gone.Id }, Assert.Single(rec.RemoveCalls));
            // One link call, after the removal, for the copy that really left only.
            var links = Assert.Single(rec.LinkCalls);
            Assert.DoesNotContain(gone.Id, rec.TracksAtLink!);
            Assert.Equal(2, links.Count);
            var own = links.Single(l => l.AlbumId == gone.AlbumId);
            Assert.Equal((kept.Id, 2, 7), (own.TrackId, own.DiscNumber, own.TrackNumber));
            var comp = links.Single(l => l.AlbumId == hits.Id);
            Assert.Equal((kept.Id, 1, 3), (comp.TrackId, comp.DiscNumber, comp.TrackNumber));
            Assert.DoesNotContain(links, l => l.TrackId == keptOther.Id);
            Assert.True(File.Exists(refused.FilePath));

            // The favourite and the lyrics went to the copy that stays.
            Assert.True(kept.IsFavorite);
            Assert.Equal(favouredAt, kept.FavoritedAt);
            Assert.Contains(kept, rec.SavedUserState);
            Assert.Equal("[00:01.00]words", File.ReadAllText(Path.ChangeExtension(kept.FilePath, ".lrc")));
            Assert.False(File.Exists(Path.ChangeExtension(gone.FilePath, ".lrc")));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    /// <summary>Lead note 12-14: removing a song drops every song link naming it. A compilation
    /// already linked to the single's file (its own copy gone long ago, or the link waiting while
    /// the compilation is hidden) would lose the song when the single's file goes because the
    /// album's copy is better: Apply carries that link over to the kept copy, same place.</summary>
    [Fact]
    public async Task Apply_CarriesAStoredSongLinkToTheRemovedCopy_OverToTheKeptCopy()
    {
        var dir = TempDir();
        try
        {
            var albumCopy = OnDisk(dir, "Flex Musix", "Blonde", 1);
            var albumOther = OnDisk(dir, "Flex Musix", "Rocky", 2);
            var singleCopy = OnDisk(dir, "Blonde - Single", "Blonde", 1, codec: "MP3", size: 7_000_000);
            var singleB = OnDisk(dir, "Blonde - Single", "Blonde (Instrumental)", 2, codec: "MP3");
            var hitsId = Track.ComputeAlbumId("Various Artists", "Hits");   // not built right now (hidden)
            var placed = new AlbumSongLink { AlbumId = hitsId, TrackId = singleCopy.Id, DiscNumber = 2, TrackNumber = 5 };
            var unplaced = new AlbumSongLink { AlbumId = Guid.NewGuid(), TrackId = singleCopy.Id };
            var unrelated = new AlbumSongLink { AlbumId = hitsId, TrackId = albumOther.Id, TrackNumber = 1 };

            var fake = new FakeLibraryService();
            fake.TrackList.AddRange(new[] { albumCopy, albumOther, singleCopy, singleB });
            var (library, rec) = LibraryRecorder.Over(fake);
            rec.AlbumList.AddRange(new[] { AlbumOf(albumCopy, albumOther), AlbumOf(singleCopy, singleB) });
            rec.SongLinks.AddRange(new[] { placed, unplaced, unrelated });
            var service = new DuplicateFinderService(library, (string path, out bool declined) => { declined = false; File.Delete(path); return true; });
            var vm = new DuplicateFinderViewModel(service)
            {
                IsLinkMode = true,
                Confirm = _ => Task.FromResult(true),
                RepointPlaylists = _ => Task.CompletedTask,
            };
            // The real service scans off the calling thread.
            for (var i = 0; i < 200 && (vm.IsBusy || vm.LinkPairs.Count == 0); i++) await Task.Delay(10);
            var row = vm.LinkPairs.SelectMany(p => p.Rows).Single();
            Assert.Equal(singleCopy.Id, row.TrackId);
            Assert.Equal(albumCopy.Id, row.KeptId);

            await vm.LinkSelectedCommand.ExecuteAsync(null);

            var links = Assert.Single(rec.LinkCalls);
            Assert.All(links, l => Assert.Equal(albumCopy.Id, l.TrackId));
            Assert.Equal(3, links.Count);
            Assert.Contains(links, l => l.AlbumId == singleCopy.AlbumId && l.DiscNumber == 1 && l.TrackNumber == 1);
            Assert.Contains(links, l => l.AlbumId == hitsId && l.DiscNumber == 2 && l.TrackNumber == 5);
            // A link that named no place gets the removed copy's own, not the kept copy's.
            Assert.Contains(links, l => l.AlbumId == unplaced.AlbumId && l.DiscNumber == 1 && l.TrackNumber == 1);
            Assert.Equal("Linked 1 song, freed 6.7 MB", vm.ResultMessage);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task Service_KeepsTheKeptCopysOwnLyrics_AndTrashesTheRemovedOnes()
    {
        var dir = TempDir();
        try
        {
            var kept = OnDisk(dir, "Flex Musix", "Blonde", 1);
            var gone = OnDisk(dir, "FLXTRA", "Blonde", 7, codec: "MP3");
            var keptLrc = Path.ChangeExtension(kept.FilePath, ".lrc");
            var goneLrc = Path.ChangeExtension(gone.FilePath, ".lrc");
            File.WriteAllText(keptLrc, "own");
            File.WriteAllText(goneLrc, "other");
            var trashed = new List<string>();
            var fake = new FakeLibraryService();
            fake.TrackList.AddRange(new[] { kept, gone });
            var (library, rec) = LibraryRecorder.Over(fake);
            var service = new DuplicateFinderService(library, (string path, out bool declined) =>
            {
                declined = false;
                trashed.Add(path);
                File.Delete(path);
                return true;
            });

            await service.DeleteAndLinkAsync(new[] { gone.Id }, new Dictionary<Guid, Guid> { [gone.Id] = kept.Id }, moveLyrics: true);

            Assert.Equal("own", File.ReadAllText(keptLrc));
            Assert.Contains(goneLrc, trashed);
            Assert.False(kept.IsFavorite);
            Assert.Empty(rec.SavedUserState);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task Service_ACopyKeptOnItsOwnRelease_LinksNothing()
    {
        var dir = TempDir();
        try
        {
            var flac = OnDisk(dir, "Album", "Song", 1);
            var mp3 = OnDisk(dir, "Album", "Song", 9, codec: "MP3");
            var fake = new FakeLibraryService();
            fake.TrackList.AddRange(new[] { flac, mp3 });
            var (library, rec) = LibraryRecorder.Over(fake);
            var service = new DuplicateFinderService(library, (string path, out bool declined) => { declined = false; File.Delete(path); return true; });

            var result = await service.DeleteAndLinkAsync(new[] { mp3.Id }, new Dictionary<Guid, Guid> { [mp3.Id] = flac.Id }, moveLyrics: false);

            Assert.Equal(1, result.Trashed);
            Assert.Equal(0, result.Linked);
            Assert.Empty(rec.LinkCalls);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }
}

/// <summary>The dialog's mode switch, headless: Duplicates first and picked, a real click on
/// Link &amp; Save Space shows its list, its Link button and what the ticked songs free.</summary>
public class ReleaseLinkDialogTests
{
    private static void EnsureAppStyles()
    {
        var app = Avalonia.Application.Current!;
        if (app.Resources.TryGetResource("HeartFillIcon", null, out _)) return;
        app.Resources["InterSemiBold"] = Avalonia.Media.FontFamily.Default;
        app.Resources.MergedDictionaries.Add(new Avalonia.Markup.Xaml.Styling.ResourceInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Icons.axaml") });
        app.Styles.Add(new Avalonia.Markup.Xaml.Styling.StyleInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Styles.axaml") });
    }

    private static bool PumpUntil(Func<bool> condition, int budgetMs = 3000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < budgetMs)
        {
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            if (condition()) return true;
            Thread.Sleep(5);
        }
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        return condition();
    }

    private static void Click(Avalonia.Controls.Window win, Avalonia.Controls.Control c)
    {
        var centre = c.TranslatePoint(new Avalonia.Point(c.Bounds.Width / 2, c.Bounds.Height / 2), win)!.Value;
        Avalonia.Headless.HeadlessWindowExtensions.MouseDown(win, centre, Avalonia.Input.MouseButton.Left);
        Avalonia.Headless.HeadlessWindowExtensions.MouseUp(win, centre, Avalonia.Input.MouseButton.Left);
    }

    private sealed class Stub(ReleaseLinkScan scan) : IDuplicateFinderService
    {
        public Task<IReadOnlyList<DuplicateGroup>> FindAsync(int durationToleranceSeconds = DuplicateMatcher.DefaultDurationToleranceSeconds,
            CancellationToken ct = default) => Task.FromResult<IReadOnlyList<DuplicateGroup>>(Array.Empty<DuplicateGroup>());
        public Task<ReleaseLinkScan> FindReleaseCopiesAsync(CancellationToken ct = default) => Task.FromResult(scan);
        public Task<int> DeleteAsync(IReadOnlyList<Guid> trackIds, CancellationToken ct = default) => throw new NotSupportedException();
    }

    [Avalonia.Headless.XUnit.AvaloniaFact]
    public void ModeSwitch_ShowsLinkAndSaveSpace_WithItsListAndButton()
    {
        EnsureAppStyles();
        Track T(string album, string codec, long size) => new()
        {
            Id = Guid.NewGuid(), Title = "Blonde", Artist = "OsamaSon", AlbumArtist = "OsamaSon", Album = album,
            AlbumId = Track.ComputeAlbumId("OsamaSon", album), Duration = TimeSpan.FromSeconds(200),
            FilePath = $@"C:\Music\{album}\Blonde.{codec.ToLowerInvariant()}", Codec = codec, Bitrate = codec == "FLAC" ? 900 : 320,
            SampleRate = 44100, FileSize = size,
        };
        var kept = T("Flex Musix", "FLAC", 30_000_000);
        var gone = T("FLXTRA", "MP3", 7_000_000);
        var bonus = T("FLXTRA", "MP3", 5_000_000);
        bonus.Title = "Bonus";
        var scan = ReleaseLinkMatcher.Find(new[] { kept, gone, bonus });
        var vm = new DuplicateFinderViewModel(new Stub(scan));
        var win = new Noctis.Views.DuplicateFinderDialog(vm) { RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark, Width = 1100, Height = 820 };
        win.Show();
        try
        {
            var all = () => Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(win).ToList();
            var dupSeg = all().OfType<Avalonia.Controls.RadioButton>().Single(r => r.Name == "DuplicatesModeSeg");
            var linkSeg = all().OfType<Avalonia.Controls.RadioButton>().Single(r => r.Name == "LinkModeSeg");
            var delete = all().OfType<Avalonia.Controls.Button>().Single(b => b.Name == "DeleteButton");
            var link = all().OfType<Avalonia.Controls.Button>().Single(b => b.Name == "LinkButton");
            Assert.True(PumpUntil(() => linkSeg.Bounds.Width > 0));

            // Opens on Duplicates, unchanged: its Delete button, not Link.
            Assert.True(dupSeg.IsChecked);
            Assert.False(linkSeg.IsChecked);
            Assert.Equal("Duplicates", dupSeg.Content);
            Assert.Equal("Link & Save Space", linkSeg.Content);
            Assert.True(delete.IsVisible);
            Assert.False(link.IsVisible);
            // The switch's order: Duplicates first.
            Assert.True(dupSeg.TranslatePoint(default, win)!.Value.X < linkSeg.TranslatePoint(default, win)!.Value.X);

            Click(win, linkSeg);
            Assert.True(PumpUntil(() => vm.IsLinkMode && link.IsVisible), "the click did not switch the mode");
            Assert.False(delete.IsVisible);
            Assert.True(link.IsEnabled);
            Assert.True(PumpUntil(() => all().OfType<Avalonia.Controls.TextBlock>().Any(t => t.Text == "Gives up its files" && t.IsEffectivelyVisible)));
            Assert.Contains(all().OfType<Avalonia.Controls.TextBlock>(), t => t.Name == "LinkSummaryText" && t.IsEffectivelyVisible && t.Text == "1 song · frees 6.7 MB");
            Assert.Contains(all().OfType<Avalonia.Controls.TextBlock>(), t => t.Text == vm.LinkPairs[0].Rows[0].KeptQuality && t.IsEffectivelyVisible);

            // The release that gives up its files stands left of the one that keeps them; the
            // button between them swaps the two, and back.
            double X(string text) => all().OfType<Avalonia.Controls.TextBlock>().First(t => t.Text == text && t.IsEffectivelyVisible).TranslatePoint(default, win)!.Value.X;
            Assert.True(X("FLXTRA") < X("Flex Musix"));
            var swap = all().OfType<Avalonia.Controls.Button>().Single(b => b.Classes.Contains("lk-swap"));
            Click(win, swap);
            Assert.True(PumpUntil(() => X("FLXTRA") > X("Flex Musix")));
            Assert.Equal(gone.Id, vm.LinkPairs[0].Rows[0].KeptId);
            Assert.Equal("1 song · frees 28.6 MB", vm.LinkSummary);
            Click(win, swap);
            Assert.True(PumpUntil(() => vm.LinkPairs[0].Rows[0].KeptId == kept.Id));

            // A click on the song's card: both files stay, the Link button greys out.
            var card = all().OfType<Avalonia.Controls.Primitives.ToggleButton>()
                .Single(t => t.Classes.Contains("lk-row") && t.DataContext is DuplicateFinderViewModel.LinkRow);
            Assert.True(card.IsChecked);
            Click(win, card);
            Assert.True(PumpUntil(() => !vm.LinkPairs[0].Rows[0].Link && !link.IsEnabled));

            // And back to Duplicates.
            Click(win, dupSeg);
            Assert.True(PumpUntil(() => vm.IsDuplicatesMode && delete.IsVisible && !link.IsVisible));
        }
        finally { win.Close(); PumpUntil(() => !win.IsVisible); }
    }
}

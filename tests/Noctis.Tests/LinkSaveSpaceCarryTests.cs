using Noctis.Models;
using Noctis.Services;
using Noctis.Services.Sync;
using Noctis.ViewModels;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Link &amp; Save Space, 12-14 gaps. One: an explicit copy and one with no advisory at all were
/// never paired (the group key held IsExplicit); they pair now when the audio evidence agrees
/// (length, no clean tag in the file, no clean release, the same ISRC where both have one), and
/// the copy that stays keeps the explicit mark. Two: a removed copy's plays were lost (count,
/// last played, the logged plays under its dead id, a rating); they go to the kept copy now (the
/// playlists' side is in DuplicateDeletePlaylistTests).
/// </summary>
public class LinkSaveSpaceCarryTests
{
    private static Track Song(string album, string title = "Blonde", int seconds = 200, string codec = "FLAC", int kbps = 900,
        long size = 30_000_000, int year = 2020, bool isExplicit = false, string? path = null, string artist = "OsamaSon")
        => new()
        {
            Id = Guid.NewGuid(),
            Title = title,
            Artist = artist,
            AlbumArtist = artist,
            Album = album,
            AlbumId = Track.ComputeAlbumId(artist, album),
            Duration = TimeSpan.FromSeconds(seconds),
            FilePath = path ?? $@"C:\Music\{artist}\{album}\{title}{(codec == "FLAC" ? ".flac" : ".mp3")}",
            Codec = codec,
            Bitrate = kbps,
            SampleRate = 44100,
            BitsPerSample = codec == "FLAC" ? 16 : 0,
            FileSize = size,
            Year = year,
            TrackNumber = 1,
            DiscNumber = 1,
            IsExplicit = isExplicit,
        };

    private static Album AlbumOf(params Track[] tracks) => new()
    {
        Id = tracks[0].AlbumId,
        Name = tracks[0].Album,
        Artist = tracks[0].AlbumArtist,
        Year = tracks[0].Year,
        Tracks = tracks.ToList(),
        TrackCount = tracks.Length,
    };

    private static ReleaseLinkScan Find(Func<Track, ReleaseFileTags?>? tags, params Album[] albums)
        => ReleaseLinkMatcher.Find(albums.SelectMany(a => a.Tracks), albums.ToDictionary(a => a.Id), readTags: tags);

    private static Func<Track, ReleaseFileTags?> Tags(Dictionary<Guid, ReleaseFileTags?> byId)
        => t => byId.TryGetValue(t.Id, out var tags) ? tags : new ReleaseFileTags(0, string.Empty);

    // ── Gap 1: explicit and untagged ────────────────────────────────────────

    [Fact]
    public void ExplicitAndUntagged_SameLength_Pair_AndSaySo()
    {
        var dirty = Song("Flex Musix", isExplicit: true);
        var untagged = Song("Blonde - Single", seconds: 201, codec: "MP3", kbps: 320, size: 7_000_000);

        var song = Assert.Single(Find(Tags(new()), AlbumOf(dirty), AlbumOf(untagged)).Songs);

        Assert.Same(dirty, song.Keep);                     // the quality rule, unchanged
        Assert.Same(untagged, Assert.Single(song.Others));
        Assert.True(song.MixedExplicit);
    }

    [Fact]
    public void ExplicitAndUntagged_TheUntaggedBetterCopyStays_TheSongIsStillMixed()
    {
        var dirtyMp3 = Song("Flex Musix", isExplicit: true, codec: "MP3", kbps: 320, size: 7_000_000);
        var untaggedFlac = Song("Blonde - Single");
        var song = Assert.Single(Find(Tags(new()), AlbumOf(dirtyMp3), AlbumOf(untaggedFlac)).Songs);
        Assert.Same(untaggedFlac, song.Keep);
        Assert.Same(dirtyMp3, Assert.Single(song.Others));
        Assert.True(song.MixedExplicit);
    }

    [Fact]
    public void ExplicitAndClean_NeverPair()
    {
        var dirty = Song("Flex Musix", isExplicit: true);
        // Its file says clean (ITUNESADVISORY=2): the scanned flag alone reads it as untagged.
        var taggedClean = Song("Blonde - Single", codec: "MP3", kbps: 320);
        Assert.Empty(Find(Tags(new() { [taggedClean.Id] = new ReleaseFileTags(2, string.Empty) }), AlbumOf(dirty), AlbumOf(taggedClean)).Songs);

        // A release named clean or edited.
        Assert.Empty(Find(Tags(new()), AlbumOf(dirty), AlbumOf(Song("Flex Musix (Clean)", codec: "MP3"))).Songs);
        Assert.Empty(Find(Tags(new()), AlbumOf(dirty), AlbumOf(Song("Flex Musix [Edited Version]", codec: "MP3"))).Songs);

        // A release holding both versions: its untagged one is its clean edit.
        var both = AlbumOf(Song("Hits", isExplicit: true, codec: "MP3"), Song("Hits", codec: "MP3", path: @"C:\Music\Hits\Blonde (2).mp3"));
        var scan = Find(Tags(new()), AlbumOf(dirty), both);
        var song = Assert.Single(scan.Songs);
        Assert.All(new[] { song.Keep }.Concat(song.Others), t => Assert.True(t.IsExplicit));
        Assert.False(song.MixedExplicit);
    }

    [Fact]
    public void ExplicitAndUntagged_DifferentLength_DoNotPair()
    {
        var dirty = Song("Flex Musix", isExplicit: true, seconds: 200);
        var untagged = Song("Blonde - Single", seconds: 203, codec: "MP3");
        Assert.Empty(Find(Tags(new()), AlbumOf(dirty), AlbumOf(untagged)).Songs);
    }

    [Fact]
    public void ExplicitAndUntagged_TheISRC_DecidesWhereBothHaveOne_AndAnUnreadableFileDoesNotPair()
    {
        var dirty = Song("Flex Musix", isExplicit: true);
        var untagged = Song("Blonde - Single", codec: "MP3");
        Assert.Empty(Find(Tags(new() { [dirty.Id] = new(1, "USRC17607839"), [untagged.Id] = new(0, "USRC17607840") }),
            AlbumOf(dirty), AlbumOf(untagged)).Songs);
        Assert.Single(Find(Tags(new() { [dirty.Id] = new(1, "US-RC1-76-07839"), [untagged.Id] = new(0, "usrc17607839") }),
            AlbumOf(dirty), AlbumOf(untagged)).Songs);
        // Only one side has an ISRC: the rest of the evidence decides.
        Assert.Single(Find(Tags(new() { [untagged.Id] = new(0, "USRC17607840") }), AlbumOf(dirty), AlbumOf(untagged)).Songs);
        // Its tags could not be read: no evidence, no pair.
        Assert.Empty(Find(Tags(new() { [untagged.Id] = null }), AlbumOf(dirty), AlbumOf(untagged)).Songs);
    }

    [Fact]
    public void UntaggedAndUntagged_Unchanged_AndNoFileIsRead()
    {
        var a = Song("Flex Musix");
        var b = Song("Blonde - Single", seconds: 201, codec: "MP3");
        var reads = 0;
        var song = Assert.Single(Find(_ => { reads++; return new ReleaseFileTags(0, string.Empty); }, AlbumOf(a), AlbumOf(b)).Songs);
        Assert.Same(a, song.Keep);
        Assert.Same(b, Assert.Single(song.Others));
        Assert.False(song.MixedExplicit);
        Assert.Equal(0, reads);

        // Two explicit copies, as before: not mixed.
        var e1 = Song("Flex Musix", isExplicit: true);
        var e2 = Song("FLXTRA", isExplicit: true, codec: "MP3");
        Assert.False(Assert.Single(Find(Tags(new()), AlbumOf(e1), AlbumOf(e2)).Songs).MixedExplicit);
    }

    // ── The view model: the note, unticked, and the mark carried ────────────

    private sealed class Stub(ReleaseLinkScan scan) : IDuplicateFinderService
    {
        public List<(List<Guid> Ids, bool CarryExplicit)> Calls { get; } = new();
        public Task<IReadOnlyList<DuplicateGroup>> FindAsync(int durationToleranceSeconds = DuplicateMatcher.DefaultDurationToleranceSeconds,
            CancellationToken ct = default) => Task.FromResult<IReadOnlyList<DuplicateGroup>>(Array.Empty<DuplicateGroup>());
        public Task<ReleaseLinkScan> FindReleaseCopiesAsync(CancellationToken ct = default) => Task.FromResult(scan);
        public Task<int> DeleteAsync(IReadOnlyList<Guid> trackIds, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<DeleteLinkResult> DeleteAndLinkAsync(IReadOnlyList<Guid> trackIds, IReadOnlyDictionary<Guid, Guid> keptCopyOf,
            bool moveLyrics, bool carryExplicit = false, CancellationToken ct = default)
        {
            Calls.Add((trackIds.ToList(), carryExplicit));
            return Task.FromResult(new DeleteLinkResult(trackIds.Count, trackIds.Count, 0));
        }
    }

    [Fact]
    public async Task AMixedRow_StartsUntickedWithTheNote_AndApplyCarriesTheMark()
    {
        var dirty = Song("Flex Musix", isExplicit: true);
        var untagged = Song("Blonde - Single", codec: "MP3", kbps: 320, size: 7_000_000);
        var other = Song("Blonde - Single", title: "Rocky", codec: "MP3");
        var plainKeep = Song("Flex Musix", title: "Rocky");
        var bonus = Song("Blonde - Single", title: "Bonus", codec: "MP3");   // the single keeps a file of its own
        var scan = Find(Tags(new()), AlbumOf(dirty, plainKeep), AlbumOf(untagged, other, bonus));
        var service = new Stub(scan);
        var vm = new DuplicateFinderViewModel(service) { IsLinkMode = true, Confirm = _ => Task.FromResult(true), RepointPlaylists = _ => Task.CompletedTask };

        var rows = vm.LinkPairs.SelectMany(p => p.Rows).ToList();
        var mixed = rows.Single(r => r.TrackId == untagged.Id);
        Assert.False(mixed.Link);
        Assert.Equal("Only one copy is marked explicit: check both are the same version", mixed.Note);
        var plain = rows.Single(r => r.TrackId == other.Id);
        Assert.True(plain.Link);
        Assert.False(plain.HasNote);

        mixed.Link = true;
        await vm.LinkSelectedCommand.ExecuteAsync(null);

        var call = Assert.Single(service.Calls);
        Assert.True(call.CarryExplicit);
        Assert.Contains(untagged.Id, call.Ids);
    }

    // ── The service: plays, favourite, rating, the logged plays, the mark ───

    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "noctis-linkcarry-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static Track OnDisk(string dir, string album, string codec = "FLAC", bool isExplicit = false)
    {
        var folder = Path.Combine(dir, album);
        Directory.CreateDirectory(folder);
        var t = Song(album, codec: codec, isExplicit: isExplicit, path: Path.Combine(folder, "Blonde" + (codec == "FLAC" ? ".flac" : ".mp3")));
        File.WriteAllText(t.FilePath, "audio");
        return t;
    }

    [Fact]
    public async Task Service_CarriesCountsLastPlayedFavouriteRatingAndLoggedPlays_ToTheKeptCopy()
    {
        var dir = TempDir();
        try
        {
            var kept = OnDisk(dir, "Flex Musix");
            var gone = OnDisk(dir, "Blonde - Single", codec: "MP3");
            var alsoGone = OnDisk(dir, "Hits", codec: "MP3");
            var refused = OnDisk(dir, "FLXTRA", codec: "MP3");
            var t1 = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
            var t2 = new DateTime(2026, 12, 5, 10, 0, 0, DateTimeKind.Utc);
            kept.PlayCount = 3; kept.LastPlayed = t1; kept.Rating = 2;
            gone.PlayCount = 5; gone.LastPlayed = t2; gone.Rating = 4; gone.IsFavorite = true;
            alsoGone.PlayCount = 1; alsoGone.LastPlayed = t1.AddDays(-1);
            refused.PlayCount = 7;

            var history = new PlayHistoryService(Path.Combine(dir, "data", "play_history.json"));
            history.RecordPlay(kept, t1);
            history.RecordPlay(gone, t2.AddHours(-1), "phone-1");
            history.RecordSkip(gone);
            history.RecordPlay(gone, t2);
            history.RecordPlay(refused, t2.AddHours(1));
            var playIds = history.Events.Select(e => e.Id).ToList();

            var fake = new FakeLibraryService();
            fake.TrackList.AddRange(new[] { kept, gone, alsoGone, refused });
            var (library, rec) = ReleaseLinkTests.LibraryRecorder.Over(fake);
            var service = new DuplicateFinderService(library, (string path, out bool declined) =>
            {
                declined = false;
                if (path == refused.FilePath) return false;
                File.Delete(path);
                return true;
            }, history);

            await service.DeleteAndLinkAsync(new[] { gone.Id, alsoGone.Id, refused.Id },
                new Dictionary<Guid, Guid> { [gone.Id] = kept.Id, [alsoGone.Id] = kept.Id, [refused.Id] = kept.Id }, moveLyrics: true);

            Assert.Equal(3 + 5 + 1, kept.PlayCount);            // the refused copy stayed: its 7 stay with it
            Assert.Equal(t2, kept.LastPlayed);
            Assert.True(kept.IsFavorite);
            Assert.Equal(4, kept.Rating);
            Assert.Contains(kept, rec.SavedUserState);
            Assert.Equal(7, refused.PlayCount);

            // The logged plays: the removed copy's are the kept copy's, skip and device and id kept.
            var events = history.Events;
            Assert.Equal(playIds, events.Select(e => e.Id).ToList());
            Assert.DoesNotContain(events, e => e.TrackId == gone.Id);
            Assert.Equal(3, events.Count(e => e.TrackId == kept.Id));
            Assert.Contains(events, e => e.TrackId == kept.Id && e.Skipped && e.Device == "phone-1");
            Assert.Single(events, e => e.TrackId == refused.Id);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    /// <summary>After the carry, a sync with a linked computer that has the same plays under the
    /// removed copy's id (its own song id for it) neither adds them again nor counts them again,
    /// and the day digests it compares are those of before, so nothing is sent back and forth.</summary>
    [Fact]
    public void AfterTheCarry_ALinkedComputersCopiesOfThePlays_AreNotTakenTwice()
    {
        var dir = TempDir();
        try
        {
            var kept = Song("Flex Musix");
            var gone = Song("Blonde - Single", codec: "MP3");
            var history = new PlayHistoryService(Path.Combine(dir, "play_history.json"));
            history.RecordPlay(gone, new DateTime(2026, 12, 2, 9, 0, 0, DateTimeKind.Utc));
            history.RecordPlay(gone, new DateTime(2026, 12, 3, 9, 0, 0, DateTimeKind.Utc));
            var before = PlaySync.Digest(history.Events, history.RemovedPlays);
            var theirs = history.Events.Select(e => new PlayHistoryEvent
            {
                Id = e.Id, TrackId = gone.Id, Title = e.Title, Artist = e.Artist, PlayedAtUtc = e.PlayedAtUtc, Device = "pc-2",
            }).ToList();

            history.RemapTrackIds(new Dictionary<Guid, Guid> { [gone.Id] = kept.Id });
            kept.PlayCount = 2;

            Assert.Equal(before, PlaySync.Digest(history.Events, history.RemovedPlays));
            var merged = history.MergePlays(theirs, Array.Empty<RemovedPlay>(), ownDevice: "pc-1");
            Assert.Equal(0, merged.Added);
            Assert.Empty(PlaySync.Count(id => id == kept.Id ? kept : null, merged.Counted ?? Array.Empty<PlayHistoryEvent>()));
            Assert.Equal(2, kept.PlayCount);
            Assert.Equal(2, history.Events.Count);
            Assert.All(history.Events, e => Assert.Equal(kept.Id, e.TrackId));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task Service_AnExplicitCopyThatLeaves_MarksTheKeptCopy_OnlyWhenAsked()
    {
        var dir = TempDir();
        try
        {
            var kept = OnDisk(dir, "Blonde - Single");                           // untagged FLAC stays
            var dirty = OnDisk(dir, "Flex Musix", codec: "MP3", isExplicit: true);
            var fake = new FakeLibraryService();
            fake.TrackList.AddRange(new[] { kept, dirty });
            var (library, _) = ReleaseLinkTests.LibraryRecorder.Over(fake);
            var marked = new List<string>();
            var service = new DuplicateFinderService(library, (string path, out bool declined) => { declined = false; File.Delete(path); return true; },
                markExplicit: p => { marked.Add(p); return true; });

            await service.DeleteAndLinkAsync(new[] { dirty.Id }, new Dictionary<Guid, Guid> { [dirty.Id] = kept.Id }, moveLyrics: true, carryExplicit: true);

            Assert.True(kept.IsExplicit);
            Assert.Equal(new[] { kept.FilePath }, marked);

            // The Duplicates mode (no carry asked): nothing is marked.
            var kept2 = OnDisk(dir, "Other");
            var dirty2 = OnDisk(dir, "Other Deluxe", codec: "MP3", isExplicit: true);
            fake.TrackList.AddRange(new[] { kept2, dirty2 });
            await service.DeleteAndLinkAsync(new[] { dirty2.Id }, new Dictionary<Guid, Guid> { [dirty2.Id] = kept2.Id }, moveLyrics: false);
            Assert.False(kept2.IsExplicit);
            Assert.Single(marked);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task Service_AnExplicitCopyTheTrashRefused_MarksNothing()
    {
        var dir = TempDir();
        try
        {
            var kept = OnDisk(dir, "Blonde - Single");
            var dirty = OnDisk(dir, "Flex Musix", codec: "MP3", isExplicit: true);
            var fake = new FakeLibraryService();
            fake.TrackList.AddRange(new[] { kept, dirty });
            var (library, _) = ReleaseLinkTests.LibraryRecorder.Over(fake);
            var marked = 0;
            var service = new DuplicateFinderService(library, (string path, out bool declined) => { declined = false; return false; },
                markExplicit: _ => { marked++; return true; });

            await service.DeleteAndLinkAsync(new[] { dirty.Id }, new Dictionary<Guid, Guid> { [dirty.Id] = kept.Id }, moveLyrics: true, carryExplicit: true);

            Assert.False(kept.IsExplicit);
            Assert.Equal(0, marked);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }
}

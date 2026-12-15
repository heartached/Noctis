using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Discord (Halil, 11-11): MUSIC (30 songs) and MUSIC - SORRY 4 DA WAIT (the same 30 plus 4)
/// should both show their full track list without keeping the 30 files twice, and likes and
/// plays should be shared. "Link Tracks From" makes the deluxe album list the original's songs
/// as the same Track instances (AlbumLinks).
/// </summary>
[Collection("ArtistCredit global configuration")]
public class AlbumLinksTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "NoctisTests", Guid.NewGuid().ToString("N"));

    public AlbumLinksTests() => ArtistCredit.ResetToDefaults();

    public void Dispose()
    {
        ArtistCredit.ResetToDefaults();
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    // ── Pure album building ──

    private static Track Song(string album, int number, string title, int seconds = 100, int disc = 1)
        => new()
        {
            Id = Guid.NewGuid(),
            Title = title,
            Album = album,
            AlbumArtist = "Playboi Carti",
            Artist = "Playboi Carti",
            TrackNumber = number,
            DiscNumber = disc,
            Duration = TimeSpan.FromSeconds(seconds),
            AlbumId = Track.ComputeAlbumId("Playboi Carti", album),
        };

    private static Album AlbumOf(params Track[] tracks) => new()
    {
        Id = tracks[0].AlbumId,
        Name = tracks[0].Album,
        Artist = tracks[0].AlbumArtist,
        Tracks = tracks.ToList(),
        TrackCount = tracks.Length,
        TotalDuration = TimeSpan.FromTicks(tracks.Sum(t => t.Duration.Ticks)),
    };

    private static Dictionary<Guid, Album> Index(params Album[] albums) => albums.ToDictionary(a => a.Id);

    private static AlbumLink Link(Album album, Album source) => new() { AlbumId = album.Id, SourceAlbumId = source.Id };

    [Fact]
    public void Attach_ListsTheSourceSongsAsTheSameInstances_InAlbumOrder_WithCountAndLength()
    {
        var music = AlbumOf(Song("MUSIC", 1, "POP MUSIC"), Song("MUSIC", 2, "EVIL J0RDAN"), Song("MUSIC", 3, "MOJO JOJO"));
        var deluxe = AlbumOf(Song("MUSIC - SORRY 4 DA WAIT", 4, "BACKD00R"), Song("MUSIC - SORRY 4 DA WAIT", 5, "DIS 1 GOT IT"));

        AlbumLinks.Attach(Index(music, deluxe), new[] { Link(deluxe, music) });

        Assert.Equal(new[] { "POP MUSIC", "EVIL J0RDAN", "MOJO JOJO", "BACKD00R", "DIS 1 GOT IT" },
            deluxe.EditionTracks.Select(t => t.Title));
        Assert.Same(music.Tracks[0], deluxe.EditionTracks[0]);
        Assert.Equal(5, deluxe.TrackCount);
        Assert.Equal(TimeSpan.FromSeconds(500), deluxe.TotalDuration);
        // The album's own files are unchanged: what edits, converts or deletes "the album" acts on.
        Assert.Equal(2, deluxe.Tracks.Count);
        Assert.Equal(3, deluxe.LinkedTracks.Count);
        Assert.Equal(new[] { music.Id }, deluxe.LinkedAlbumIds);
        // The source album is untouched.
        Assert.Equal(3, music.TrackCount);
        Assert.Same(music.Tracks, music.EditionTracks);
        Assert.False(music.HasLinkedTracks);
    }

    [Fact]
    public void Attach_TheEditionsOwnCopyOfASong_WinsOverTheLinkedOne()
    {
        var music = AlbumOf(Song("MUSIC", 1, "POP MUSIC"), Song("MUSIC", 2, "EVIL J0RDAN"));
        var deluxe = AlbumOf(Song("MUSIC - SORRY 4 DA WAIT", 1, "Pop Music"), Song("MUSIC - SORRY 4 DA WAIT", 3, "BACKD00R"));

        AlbumLinks.Attach(Index(music, deluxe), new[] { Link(deluxe, music) });

        Assert.Equal(3, deluxe.EditionTracks.Count);
        Assert.Same(deluxe.Tracks[0], deluxe.EditionTracks[0]);
        Assert.Same(music.Tracks[1], deluxe.EditionTracks[1]);
    }

    [Fact]
    public void Attach_OnATie_ABonusSetWithNoCountOfItsOwn_FollowsTheLinkedSongs()
    {
        // 12-13: the same place named twice. A bonus file whose tags do not count a longer list
        // ("1", or "1 of 1") is a bonus set: after the original's songs. It came first before.
        var music = AlbumOf(Song("MUSIC", 1, "A song"));
        var deluxe = AlbumOf(Song("MUSIC - SORRY 4 DA WAIT", 1, "Z bonus"));

        AlbumLinks.Attach(Index(music, deluxe), new[] { Link(deluxe, music) });

        Assert.Equal(new[] { "A song", "Z bonus" }, deluxe.EditionTracks.Select(t => t.Title));
        Assert.True(deluxe.EditionRenumbered);
    }

    // ── Discord (Halil, 12-13): shifted and reordered track numbers ──

    private static Track Of(Track t, int total)
    {
        t.TrackCount = total;
        return t;
    }

    /// <summary>FLXTRA: the deluxe prepends its bonus tracks (01-06 of 9) and the original's
    /// songs follow from 07. The linked files are still tagged 01-03.</summary>
    [Fact]
    public void Attach_ADeluxeThatPrependsItsBonusTracks_ListsThemFirst_ThenTheOriginalInItsOrder()
    {
        var flex = AlbumOf(Song("Flex Musix", 1, "Blonde"), Song("Flex Musix", 2, "Second"), Song("Flex Musix", 3, "Third"));
        var flxtra = AlbumOf(Enumerable.Range(1, 6).Select(i => Of(Song("Flex Musix (FLXTRA)", i, $"Bonus {i}"), 9)).ToArray());

        AlbumLinks.Attach(Index(flex, flxtra), new[] { Link(flxtra, flex) });

        Assert.Equal(new[] { "Bonus 1", "Bonus 2", "Bonus 3", "Bonus 4", "Bonus 5", "Bonus 6", "Blonde", "Second", "Third" },
            flxtra.EditionTracks.Select(t => t.Title));
        Assert.True(flxtra.EditionRenumbered);
        // Play order follows the edition, not the tags' numbers (Blonde is tagged 01).
        Assert.Equal(flxtra.EditionTracks, AlbumDetailViewModel.InAlbumOrder(flxtra, flxtra.EditionTracks.AsEnumerable().Reverse()));
        // The original album is as it was.
        Assert.False(flex.EditionRenumbered);
    }

    /// <summary>12-14: the phone's album page numbers a renumbered edition's rows by their place,
    /// as the desktop does; an album that keeps its numbers shows the tags'.</summary>
    [Fact]
    public void ThePhonesAlbumPage_NumbersARenumberedEditionsRowsByTheirPlace()
    {
        var flex = AlbumOf(Song("Flex Musix", 1, "Blonde"), Song("Flex Musix", 2, "Second"), Song("Flex Musix", 3, "Third"));
        var flxtra = AlbumOf(Enumerable.Range(1, 6).Select(i => Of(Song("Flex Musix (FLXTRA)", i, $"Bonus {i}"), 9)).ToArray());
        AlbumLinks.Attach(Index(flex, flxtra), new[] { Link(flxtra, flex) });

        var rows = Noctis.Mobile.ViewModels.AlbumPageViewModel.NumberedRows(flxtra);
        Assert.Equal(Enumerable.Range(1, 9), rows.Select(r => r.Number));
        Assert.Equal("Blonde", rows[6].Track.Title);
        Assert.Equal(1, rows[6].Track.TrackNumber); // the linked file's own tag

        // The original keeps the tags' numbers.
        Assert.Equal(new[] { 1, 2, 3 }, Noctis.Mobile.ViewModels.AlbumPageViewModel.NumberedRows(flex).Select(r => r.Number));
    }

    /// <summary>New songs set between the original's ("3 of 5", "5 of 5"): they keep their
    /// places and the linked songs fill the free ones in their order.</summary>
    [Fact]
    public void Attach_OwnSongsNumberedWithinTheWholeEdition_KeepTheirPlaces()
    {
        var original = AlbumOf(Song("Album", 1, "One"), Song("Album", 2, "Two"), Song("Album", 3, "Three"));
        var edition = AlbumOf(Of(Song("Album (Reloaded)", 3, "New A"), 5), Of(Song("Album (Reloaded)", 5, "New B"), 5));

        AlbumLinks.Attach(Index(original, edition), new[] { Link(edition, original) });

        Assert.Equal(new[] { "One", "Two", "New A", "Three", "New B" }, edition.EditionTracks.Select(t => t.Title));
    }

    /// <summary>The classic deluxe (bonus tracks numbered after the original's) is untouched.</summary>
    [Fact]
    public void Attach_NumbersThatDoNotCollide_StayInNumberOrder_AndAreNotRenumbered()
    {
        var music = AlbumOf(Song("MUSIC", 1, "POP MUSIC"), Song("MUSIC", 2, "EVIL J0RDAN"));
        var deluxe = AlbumOf(Of(Song("MUSIC - SORRY 4 DA WAIT", 3, "BACKD00R"), 3));

        AlbumLinks.Attach(Index(music, deluxe), new[] { Link(deluxe, music) });

        Assert.Equal(new[] { "POP MUSIC", "EVIL J0RDAN", "BACKD00R" }, deluxe.EditionTracks.Select(t => t.Title));
        Assert.False(deluxe.EditionRenumbered);
    }

    /// <summary>A deluxe folder that holds its own copies at shifted numbers: the same title and
    /// length is the same song whatever its number, so nothing is listed twice. Another
    /// recording under the same title (a live take of another length) is another song.</summary>
    [Fact]
    public void Attach_TheSameTitleAndLength_IsTheSameSong_WhateverItsNumber()
    {
        var flex = AlbumOf(Song("Flex Musix", 1, "Blonde", 181), Song("Flex Musix", 2, "Second", 200), Song("Flex Musix", 3, "Live One", 240));
        var flxtra = AlbumOf(
            Song("Flex Musix (FLXTRA)", 1, "Bonus", 150),
            Song("Flex Musix (FLXTRA)", 7, "BLONDE", 182),     // its own copy, renumbered, 1 s apart
            Song("Flex Musix (FLXTRA)", 9, "Live One", 300));  // another recording

        AlbumLinks.Attach(Index(flex, flxtra), new[] { Link(flxtra, flex) });

        Assert.Equal(1, flxtra.EditionTracks.Count(t => string.Equals(t.Title, "Blonde", StringComparison.OrdinalIgnoreCase)));
        Assert.Contains(flxtra.Tracks[1], flxtra.EditionTracks);          // the deluxe's own copy is the one listed
        Assert.Equal(2, flxtra.EditionTracks.Count(t => t.Title == "Live One"));
        Assert.Contains(flex.Tracks[1], flxtra.EditionTracks);            // "Second" is linked in
    }

    /// <summary>The album and its single both linked into a compilation: one song, listed once.</summary>
    [Fact]
    public void Attach_TwoSourcesCopiesOfOneSong_AreListedOnce()
    {
        var album = AlbumOf(Song("Album", 1, "Hit", 200), Song("Album", 2, "Deep Cut", 210));
        var single = AlbumOf(Song("Hit - Single", 1, "Hit", 201));
        var best = AlbumOf(Song("Best Of", 9, "New Song", 190));

        AlbumLinks.Attach(Index(album, single, best), new[] { Link(best, album), Link(best, single) });

        Assert.Equal(1, best.EditionTracks.Count(t => t.Title == "Hit"));
        Assert.Equal(3, best.EditionTracks.Count);
    }

    [Fact]
    public void Attach_TakesOnlyTheSourcesOwnSongs_NoChainsNoCycles_AndIgnoresSelfLinks()
    {
        var a = AlbumOf(Song("A", 1, "a1"));
        var b = AlbumOf(Song("B", 2, "b2"));
        var c = AlbumOf(Song("C", 3, "c3"));

        AlbumLinks.Attach(Index(a, b, c), new[] { Link(b, a), Link(c, b), Link(a, c), Link(a, a) });

        Assert.Equal(new[] { "b2", "c3" }, c.EditionTracks.Select(t => t.Title));
        Assert.Equal(new[] { "a1", "c3" }, a.EditionTracks.Select(t => t.Title));
        Assert.Equal(new[] { "a1", "b2" }, b.EditionTracks.Select(t => t.Title));
    }

    [Fact]
    public void Attach_ALinkToAMissingAlbum_Waits()
    {
        var deluxe = AlbumOf(Song("MUSIC - SORRY 4 DA WAIT", 31, "BACKD00R"));

        AlbumLinks.Attach(Index(deluxe), new[] { new AlbumLink { AlbumId = deluxe.Id, SourceAlbumId = Guid.NewGuid() } });

        Assert.False(deluxe.HasLinkedTracks);
        Assert.Same(deluxe.Tracks, deluxe.EditionTracks);
        Assert.Equal(1, deluxe.TrackCount);
    }

    [Fact]
    public void Remap_FollowsARenamedAlbum_AndKeepsALinkWhoseSongsAreMissing()
    {
        var music = AlbumOf(Song("MUSIC", 1, "POP MUSIC"), Song("MUSIC", 2, "EVIL J0RDAN"));
        var deluxe = AlbumOf(Song("MUSIC - SORRY 4 DA WAIT", 31, "BACKD00R"));
        var oldIndex = Index(music, deluxe);
        var links = new List<AlbumLink> { Link(deluxe, music) };

        // Get Info renamed the deluxe album: its song now carries a new key.
        var song = deluxe.Tracks[0];
        song.Album = "MUSIC (Deluxe)";
        song.AlbumId = Track.ComputeAlbumId(song.AlbumArtist, song.Album);
        var renamed = AlbumOf(song);
        var tracks = music.Tracks.Append(song).ToDictionary(t => t.Id);

        var remapped = AlbumLinks.Remap(links, oldIndex, tracks, Index(music, renamed));

        Assert.NotNull(remapped);
        Assert.Equal(renamed.Id, Assert.Single(remapped!).AlbumId);
        Assert.Equal(music.Id, remapped![0].SourceAlbumId);

        // The original's files are not there (hidden folder, partial scan): nothing changes.
        var withoutMusic = new Dictionary<Guid, Track> { [song.Id] = song };
        var renamedLinks = remapped;
        Assert.Null(AlbumLinks.Remap(renamedLinks, Index(music, renamed), withoutMusic, Index(renamed)));
    }

    // ── Through the library ──

    private string Music => Path.Combine(_root, "music");

    private string WriteMp3(string folder, string album, uint number, string title)
    {
        var path = Path.Combine(Music, folder, $"{number:00} {title}.mp3");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var frame = new byte[417];
        frame[0] = 0xFF; frame[1] = 0xFB; frame[2] = 0x90; frame[3] = 0x00;
        using (var fs = File.Create(path))
            for (int i = 0; i < 40; i++) fs.Write(frame, 0, frame.Length);
        using var f = TagLib.File.Create(path);
        f.Tag.Title = title;
        f.Tag.Performers = new[] { "Playboi Carti" };
        f.Tag.AlbumArtists = new[] { "Playboi Carti" };
        f.Tag.Album = album;
        f.Tag.Track = number;
        TestTagFiles.Save(f);
        return path;
    }

    private async Task<(LibraryService Library, PersistenceService Persistence)> NewLibraryAsync()
    {
        var persistence = new PersistenceService(Path.Combine(_root, "data"));
        if (!File.Exists(Path.Combine(_root, "data", "settings.json")))
            await persistence.SaveSettingsAsync(new AppSettings { MusicFolders = { Music } });
        var library = new LibraryService(new MetadataService(), persistence,
            new SqliteLibraryIndexService(persistence), new NoctisAccountLibraryTests.NoOpAudit());
        return (library, persistence);
    }

    private static readonly Guid MusicId = Track.ComputeAlbumId("Playboi Carti", "MUSIC");
    private static readonly Guid DeluxeId = Track.ComputeAlbumId("Playboi Carti", "MUSIC - SORRY 4 DA WAIT");

    /// <summary>MUSIC with 3 songs, the deluxe folder with only its bonus song (track 4), linked.</summary>
    private async Task<(LibraryService Library, PersistenceService Persistence, string BonusPath, string FirstPath)> LinkedLibraryAsync()
    {
        var first = WriteMp3("MUSIC", "MUSIC", 1, "POP MUSIC");
        WriteMp3("MUSIC", "MUSIC", 2, "EVIL J0RDAN");
        WriteMp3("MUSIC", "MUSIC", 3, "MOJO JOJO");
        var bonus = WriteMp3("MUSIC - SORRY 4 DA WAIT", "MUSIC - SORRY 4 DA WAIT", 4, "BACKD00R");
        var (library, persistence) = await NewLibraryAsync();
        await library.ScanAsync(new[] { Music });
        if (library.AllTracks.Count != 4) Assert.Fail(ScanMissReport.Describe(library, Music));

        await library.LinkAlbumTracksAsync(DeluxeId, MusicId);
        return (library, persistence, bonus, first);
    }

    [Fact]
    public async Task Link_TheDeluxeAlbumListsAllFourSongs_TheOriginalStaysThree_SongsAreNotDoubled()
    {
        var (library, persistence, _, _) = await LinkedLibraryAsync();

        var music = library.GetAlbumById(MusicId)!;
        var deluxe = library.GetAlbumById(DeluxeId)!;
        Assert.Equal(3, music.TrackCount);
        Assert.Equal(4, deluxe.TrackCount);
        Assert.Equal(new[] { "POP MUSIC", "EVIL J0RDAN", "MOJO JOJO", "BACKD00R" }, deluxe.EditionTracks.Select(t => t.Title));
        for (int i = 0; i < 3; i++) Assert.Same(music.Tracks[i], deluxe.EditionTracks[i]);

        // One row per file: Songs, the albums' own lists, an artist's play-all and a genre/folder
        // style join of several albums never meet a linked song twice.
        Assert.Equal(4, library.Tracks.Count);
        Assert.Equal(4, library.Albums.Sum(a => a.Tracks.Count));
        var artistAll = ArtistDetailViewModel.AllTracksOf(library.Albums, "Playboi Carti");
        Assert.Equal(4, artistAll.Count);
        Assert.Equal(4, artistAll.Select(t => t.Id).Distinct().Count());
        Assert.Equal(4, library.Artists.Single().TrackCount);

        // Saved with the library's settings.
        var saved = await persistence.LoadSettingsAsync();
        var link = Assert.Single(saved.AlbumLinks);
        Assert.Equal(DeluxeId, link.AlbumId);
        Assert.Equal(MusicId, link.SourceAlbumId);
    }

    [Fact]
    public async Task Link_AFavouriteAndAPlayCount_AreTheSameOnBothAlbums()
    {
        var (library, _, _, _) = await LinkedLibraryAsync();
        var deluxe = library.GetAlbumById(DeluxeId)!;

        var onDeluxe = deluxe.EditionTracks[0];
        onDeluxe.IsFavorite = true;
        onDeluxe.PlayCount += 2;

        var onMusic = library.GetAlbumById(MusicId)!.Tracks[0];
        Assert.True(onMusic.IsFavorite);
        Assert.Equal(2, onMusic.PlayCount);
        Assert.Single(library.Tracks, t => t.IsFavorite);
    }

    [Fact]
    public async Task Link_SurvivesARescanAndARestart()
    {
        var (library, _, _, _) = await LinkedLibraryAsync();

        await library.ScanAsync(new[] { Music });
        Assert.Equal(4, library.GetAlbumById(DeluxeId)!.EditionTracks.Count);

        // Restart twice: the first load rebuilds or restores, the second restores the index cache.
        for (int run = 0; run < 2; run++)
        {
            var (reloaded, persistence) = await NewLibraryAsync();
            await reloaded.LoadAsync();
            await reloaded.BackgroundInit;
            var deluxe = reloaded.GetAlbumById(DeluxeId)!;
            Assert.Equal(4, deluxe.TrackCount);
            Assert.Equal(1, deluxe.Tracks.Count);
            Assert.Same(reloaded.GetAlbumById(MusicId)!.Tracks[0], deluxe.EditionTracks[0]);
            await Task.Delay(300); // the index cache is written in the background

            // The cache keeps the own files (what its restore checks against), not the edition.
            var cache = await persistence.LoadIndexCacheAsync();
            Assert.NotNull(cache);
            var entry = cache!.Albums.Single(a => a.Id == DeluxeId);
            Assert.Equal(1, entry.TrackCount);
            Assert.Single(entry.TrackIds);
        }
    }

    [Fact]
    public async Task Link_RemovingALinkedSong_TakesItOffBothAlbums()
    {
        var (library, _, _, first) = await LinkedLibraryAsync();
        var song = library.GetAlbumById(MusicId)!.Tracks.Single(t => t.FilePath == first);

        await library.RemoveTrackAsync(song.Id);

        Assert.Equal(2, library.GetAlbumById(MusicId)!.TrackCount);
        var deluxe = library.GetAlbumById(DeluxeId)!;
        Assert.Equal(3, deluxe.TrackCount);
        Assert.DoesNotContain(deluxe.EditionTracks, t => t.Id == song.Id);
    }

    [Fact]
    public async Task Link_TheDeluxeAlbumsOwnFileGoing_LeavesTheOriginalAlone()
    {
        var (library, _, bonus, _) = await LinkedLibraryAsync();
        File.Delete(bonus);

        await library.ScanAsync(new[] { Music });

        Assert.Null(library.GetAlbumById(DeluxeId));
        Assert.Equal(3, library.GetAlbumById(MusicId)!.TrackCount);
        Assert.Equal(3, library.Tracks.Count);
    }

    [Fact]
    public async Task Unlink_RestoresTheDeluxeAlbumToItsOwnFiles()
    {
        var (library, persistence, _, _) = await LinkedLibraryAsync();

        await library.UnlinkAlbumTracksAsync(DeluxeId, MusicId);

        var deluxe = library.GetAlbumById(DeluxeId)!;
        Assert.Equal(1, deluxe.TrackCount);
        Assert.False(deluxe.HasLinkedTracks);
        Assert.Same(deluxe.Tracks, deluxe.EditionTracks);
        Assert.Empty((await persistence.LoadSettingsAsync()).AlbumLinks);
    }

    [Fact]
    public void Candidates_AreTheArtistsOtherAlbums_NotYetLinked()
    {
        var music = AlbumOf(Song("MUSIC", 1, "POP MUSIC"));
        var wlr = AlbumOf(Song("Whole Lotta Red", 1, "Rockstar Made"));
        var deluxe = AlbumOf(Song("MUSIC - SORRY 4 DA WAIT", 31, "BACKD00R"));
        AlbumLinks.Attach(Index(music, wlr, deluxe), new[] { Link(deluxe, music) });

        Assert.Equal(new[] { wlr }, AlbumLinks.Candidates(deluxe, new[] { music, wlr, deluxe }));
    }
}

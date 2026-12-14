using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Discord (Halil, 12-13): one song on a single, on the album and on a greatest hits
/// compilation, kept as one file and listed on all three. The desktop side: the album page
/// lists a linked song at its place (row number, disc group, play order), Link Songs links songs
/// by hand without touching a file, a song-linked row unlinks from its menu, Link Tracks From
/// offers releases that credit the album's artist whatever their album artist says, and a song
/// removed from the library takes its links with it while a missing one keeps them.
/// </summary>
[Collection("ArtistCredit global configuration")]
public class AlbumSongLinksDesktopTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "NoctisTests", Guid.NewGuid().ToString("N"));

    public AlbumSongLinksDesktopTests() => ArtistCredit.ResetToDefaults();

    public void Dispose()
    {
        ArtistCredit.ResetToDefaults();
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private string Music => Path.Combine(_root, "music");

    private string WriteMp3(string folder, string album, uint number, string title,
        string artist = "OsamaSon", string albumArtist = "OsamaSon", uint disc = 1)
    {
        var path = Path.Combine(Music, folder, $"{disc}-{number:00} {title}.mp3");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var frame = new byte[417];
        frame[0] = 0xFF; frame[1] = 0xFB; frame[2] = 0x90; frame[3] = 0x00;
        using (var fs = File.Create(path))
            for (int i = 0; i < 40; i++) fs.Write(frame, 0, frame.Length);
        using var f = TagLib.File.Create(path);
        f.Tag.Title = title;
        f.Tag.Performers = new[] { artist };
        f.Tag.AlbumArtists = new[] { albumArtist };
        f.Tag.Album = album;
        f.Tag.Track = number;
        f.Tag.Disc = disc;
        TestTagFiles.Save(f);
        return path;
    }

    private static void Retag(string path, string album)
    {
        using var f = TagLib.File.Create(path);
        f.Tag.Album = album;
        TestTagFiles.Save(f);
    }

    /// <summary>The single "Album B - Single" (Hit, track 2), the album "Album B" (Intro 1,
    /// Outro 3) and the compilation "Greatest Hits" by Various Artists (two other artists' songs,
    /// 1 and 3).</summary>
    private async Task<(LibraryService Library, PersistenceService Persistence, string HitPath, string IntroPath)> LibraryAsync()
    {
        var hit = WriteMp3("Single", "Album B - Single", 2, "Hit");
        var intro = WriteMp3("Album B", "Album B", 1, "Intro");
        WriteMp3("Album B", "Album B", 3, "Outro");
        WriteMp3("Greatest Hits", "Greatest Hits", 1, "Other", "Someone", "Various Artists");
        WriteMp3("Greatest Hits", "Greatest Hits", 3, "Third", "Else", "Various Artists");
        var persistence = new PersistenceService(Path.Combine(_root, "data"));
        if (!File.Exists(Path.Combine(_root, "data", "settings.json")))
            await persistence.SaveSettingsAsync(new AppSettings { MusicFolders = { Music } });
        var library = new LibraryService(new MetadataService(), persistence,
            new SqliteLibraryIndexService(persistence), new NoctisAccountLibraryTests.NoOpAudit());
        await library.ScanAsync(new[] { Music });
        if (library.AllTracks.Count != 5) Assert.Fail(ScanMissReport.Describe(library, Music));
        return (library, persistence, hit, intro);
    }

    private static Album AlbumNamed(ILibraryService library, string name) => library.Albums.Single(a => a.Name == name);

    private static AlbumDetailViewModel Page(Album album, LibraryService library, PersistenceService persistence)
    {
        var player = new PlayerViewModel(new FakeAudioPlayer(), library, persistence, new FakeAnimatedCoverService());
        return new AlbumDetailViewModel(album, player, persistence, library, new SidebarViewModel(persistence, library),
            new AlbumAddSongs282Tests.AlbumPageLastFm());
    }

    private static void Pump()
    {
        for (var i = 0; i < 20; i++) Dispatcher.UIThread.RunJobs();
    }

    // ── The album page at the link's place ──

    [AvaloniaFact]
    public async Task ACompilation_ListsTheSinglesSong_AtTheLinksPlace_NumberDiscAndPlayOrder()
    {
        var (library, persistence, hitPath, _) = await LibraryAsync();
        var hit = library.Tracks.Single(t => t.FilePath == hitPath);
        var hits = AlbumNamed(library, "Greatest Hits");

        // The single's song (track 2 on its own release) stands in for the compilation's track 4.
        await library.LinkAlbumSongsAsync(new[] { new AlbumSongLink { AlbumId = hits.Id, TrackId = hit.Id, TrackNumber = 4 } });
        var page = Page(library.GetAlbumById(hits.Id)!, library, persistence);

        Assert.Equal(new[] { "Other", "Third", "Hit" }, page.Tracks.Select(t => t.Title));
        Assert.Equal(new[] { 1, 3, 4 }, page.Tracks.Select(page.DisplayNumberOf));
        Assert.Single(page.DiscGroups);
        Assert.True(page.IsSongLinked(hit));
        Assert.False(page.IsSongLinked(page.Tracks[0]));

        // A place on disc 2: the row is grouped under disc 2 and numbered 1 there, though its
        // own tag says disc 1, track 2 (the rows' order is the same: the regrouping alone counts).
        await library.LinkAlbumSongsAsync(new[] { new AlbumSongLink { AlbumId = hits.Id, TrackId = hit.Id, DiscNumber = 2, TrackNumber = 1 } });
        Pump();
        Assert.Equal(2, page.DiscGroups.Count);
        Assert.Equal(new[] { "Other", "Third" }, page.DiscGroups[0].Tracks.Select(t => t.Title));
        Assert.Same(hit, Assert.Single(page.DiscGroups[1].Tracks));
        Assert.Equal(1, page.DisplayNumberOf(hit));
        Assert.Equal(new[] { "Other", "Third", "Hit" }, page.Tracks.Select(t => t.Title));
        Assert.Equal(new[] { "Other", "Third", "Hit" },
            AlbumDetailViewModel.InAlbumOrder(page.Album, page.Tracks.Reverse()).Select(t => t.Title));
        Assert.Equal(new[] { "Hit" }, AlbumDetailViewModel.InAlbumOrder(page.Album, page.Tracks.Where(t => AlbumDetailViewModel.DiscOn(page.Album, t) == 2)).Select(t => t.Title));
        // Play on the album's tile (Albums grid, Home, Favorites, the artist page) runs the same list.
        Assert.Equal(page.Tracks, Helpers.AlbumTile.EditionOrder(page.Album));
        // The song is still the single's: its file and own album are untouched.
        Assert.Equal(2, hit.TrackNumber);
        Assert.Contains(hit, AlbumNamed(library, "Album B - Single").Tracks);

        page.Dispose();
    }

    // ── Link Songs and Unlink from This Album ──

    [AvaloniaFact]
    public async Task LinkSongs_ListsTheSongHereToo_NoFileChanges_ThenTheRowUnlinks()
    {
        var (library, persistence, hitPath, _) = await LibraryAsync();
        var albumB = AlbumNamed(library, "Album B");
        var page = Page(albumB, library, persistence);
        Assert.True(page.CanLinkSongs);
        var before = File.GetLastWriteTimeUtc(hitPath);

        AddSongsDialogViewModel? picker = null;
        page.OpenLinkSongs = album => LinkSongsToAlbumFlow.RunAsync(album, library, async vm =>
        {
            picker = vm;
            await vm.Pending;
            // "Album B - Single" shares the album's name: suggested. The album's own songs never are.
            Assert.Equal(new[] { "Hit" }, vm.Results.Select(r => r.Track.Title));
            vm.ToggleSelectCommand.Execute(vm.Results[0]);
            Assert.Equal("Link 1 song", vm.AddButtonText);
            vm.AddCommand.Execute(null);
        });
        await page.LinkSongsCommand.ExecuteAsync(null);
        Pump();

        Assert.NotNull(picker);
        Assert.True(picker!.IsLinkMode);
        Assert.Equal("Link songs to Album B", picker.Title);
        Assert.Contains("No file is changed", picker.FooterNote);

        // Listed here at its own number, still on its single, the file not written.
        Assert.Equal(new[] { "Intro", "Hit", "Outro" }, page.Tracks.Select(t => t.Title));
        Assert.Equal(new[] { 1, 2, 3 }, page.Tracks.Select(page.DisplayNumberOf));
        var hit = page.Tracks[1];
        Assert.Contains(hit, AlbumNamed(library, "Album B - Single").Tracks);
        Assert.Equal(before, File.GetLastWriteTimeUtc(hitPath));
        var link = Assert.Single((await persistence.LoadSettingsAsync()).AlbumSongLinks);
        Assert.Equal((albumB.Id, hit.Id, 0, 0), (link.AlbumId, link.TrackId, link.DiscNumber, link.TrackNumber));

        // Songs on the album (own or linked) are not offered again.
        using (var again = new AddSongsDialogViewModel(library.Tracks.ToList(), page.Album, link: true))
        {
            await again.Pending;
            Assert.Empty(again.Results);
        }

        // The row's Unlink from This Album: gone from here, still on the single.
        Assert.True(page.IsSongLinked(hit));
        await page.UnlinkSongCommand.ExecuteAsync(hit);
        Pump();
        Assert.Equal(new[] { "Intro", "Outro" }, page.Tracks.Select(t => t.Title));
        Assert.Contains(hit, AlbumNamed(library, "Album B - Single").Tracks);
        Assert.Empty((await persistence.LoadSettingsAsync()).AlbumSongLinks);

        page.Dispose();
    }

    [Fact]
    public void Views_WireLinkSongs_InTheAlbumMenu_AndUnlinkOnTheRowMenu()
    {
        var src = Path.Combine(RepoRoot(), "src", "Noctis");
        var xaml = File.ReadAllText(Path.Combine(src, "Views", "AlbumDetailView.axaml"));
        var addSongs = xaml.IndexOf("Header=\"{loc:T AlbumDetail.AddSongs}\"", StringComparison.Ordinal);
        var linkSongs = xaml.IndexOf("Header=\"{loc:T AlbumDetail.LinkSongs}\"", StringComparison.Ordinal);
        Assert.True(addSongs > 0 && linkSongs > addSongs);
        Assert.Contains("Command=\"{Binding LinkSongsCommand}\"", xaml);
        var code = File.ReadAllText(Path.Combine(src, "Views", "AlbumDetailView.axaml.cs"));
        Assert.Contains("UnlinkFromAlbum.Command = vm.UnlinkSongCommand", code);
        Assert.Contains("UnlinkFromAlbum.IsVisible = vm.IsSongLinked(track)", code);
    }

    private static string RepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "Noctis.sln")) && !Directory.Exists(Path.Combine(dir, "src", "Noctis")))
            dir = Path.GetDirectoryName(dir);
        return dir ?? throw new InvalidOperationException("repo root not found");
    }

    // ── Link Tracks From across release types ──

    private static Track Song(string album, string albumArtist, string artist, string title = "Song") => new()
    {
        Id = Guid.NewGuid(), Title = title, Album = album, AlbumArtist = albumArtist, Artist = artist, TrackNumber = 1,
        AlbumId = Track.ComputeAlbumId(albumArtist, album),
    };

    private static Album AlbumOf(params Track[] tracks) => new()
    {
        Id = tracks[0].AlbumId, Name = tracks[0].Album, Artist = tracks[0].AlbumArtist, Tracks = tracks.ToList(),
    };

    [Fact]
    public void Candidates_AddReleasesCreditingTheArtist_WhateverTheirAlbumArtist()
    {
        var album = AlbumOf(Song("Album B", "OsamaSon", "OsamaSon"));
        var own = AlbumOf(Song("Flex Musix", "OsamaSon", "OsamaSon"));
        var featured = AlbumOf(Song("Their Single", "Someone", "Someone feat. OsamaSon"));
        var compilation = AlbumOf(Song("Greatest Hits", "Various Artists", "Else"), Song("Greatest Hits", "Various Artists", "OsamaSon"));
        var unrelated = AlbumOf(Song("Parachutes", "Coldplay", "Coldplay"));
        var all = new[] { album, own, featured, compilation, unrelated };

        Assert.Equal(new[] { own, compilation, featured }, AlbumLinks.Candidates(album, new[] { album, own }, all));

        // A compilation looks for the releases of the artists on it.
        var elseAlbum = AlbumOf(Song("Else Album", "Else", "Else"));
        var withElse = all.Append(elseAlbum).ToArray();
        Assert.Equal(new[] { album, elseAlbum, featured, own }.OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase),
            AlbumLinks.Candidates(compilation, Array.Empty<Album>(), withElse));

        // "Various Artists" names no one: two compilations of different artists do not match.
        var otherCompilation = AlbumOf(Song("Summer Hits", "Various Artists", "Nobody Else"));
        Assert.DoesNotContain(otherCompilation, AlbumLinks.Candidates(compilation, Array.Empty<Album>(), withElse.Append(otherCompilation)));
    }

    [Fact]
    public void Candidates_AreBounded_TheOnesWithMostSongsByTheArtistKept_ThenByName()
    {
        var album = AlbumOf(Song("Album B", "OsamaSon", "OsamaSon"));
        var many = Enumerable.Range(0, 60)
            .Select(i => AlbumOf(Song($"Compilation {i:00}", "Various Artists", "OsamaSon")))
            .ToList();
        var big = AlbumOf(Song("Zz Best Of", "Various Artists", "OsamaSon", "A"), Song("Zz Best Of", "Various Artists", "OsamaSon", "B"));
        var linked = AlbumOf(Song("Already", "Various Artists", "OsamaSon"));
        album.LinkedAlbumIds.Add(linked.Id);

        var result = AlbumLinks.Candidates(album, Array.Empty<Album>(), many.Append(big).Append(linked).Append(album));

        Assert.Equal(AlbumLinks.MaxSharedArtistCandidates, result.Count);
        Assert.Contains(big, result);
        Assert.DoesNotContain(linked, result);
        Assert.Equal(result.OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase), result);
    }

    // ── Adjacent: a tile's Add to Playlist and Home's recent rail list the album page's songs ──

    [Fact]
    public void ATilesAddToPlaylist_AndHomesRecentRail_TakeTheLinkedSongToo_SeveralAlbumsTheirOwn()
    {
        var single = AlbumOf(Song("Hit - Single", "OsamaSon", "OsamaSon", "Hit"));
        var album = AlbumOf(Song("Album B", "OsamaSon", "OsamaSon", "Intro"));
        single.Tracks[0].TrackNumber = 2;
        var index = new[] { single, album }.ToDictionary(a => a.Id);
        AlbumLinks.Attach(index, null, new[] { new AlbumSongLink { AlbumId = album.Id, TrackId = single.Tracks[0].Id } },
            index.Values.SelectMany(a => a.Tracks).ToDictionary(t => t.Id));

        Assert.Equal(new[] { "Intro", "Hit" }, Helpers.AlbumTile.PlaylistTracks(new[] { album }).Select(t => t.Title));
        Assert.Equal(new[] { "Hit", "Intro" }, Helpers.AlbumTile.PlaylistTracks(new[] { single, album }).Select(t => t.Title));
        Assert.Equal(new[] { "Intro", "Hit" }, HomeViewModel.BuildRecentRail(new[] { album }, maxTracks: 8).Tracks.Select(t => t.Title));
    }

    // ── Through the library: removal, missing, a new album key ──

    [Fact]
    public async Task RemovingTheSong_DropsItsLinks_AMissingSongKeepsThem()
    {
        var (library, persistence, hitPath, _) = await LibraryAsync();
        var hit = library.Tracks.Single(t => t.FilePath == hitPath);
        var albumB = AlbumNamed(library, "Album B");
        var hits = AlbumNamed(library, "Greatest Hits");
        await library.LinkAlbumSongsAsync(new[]
        {
            new AlbumSongLink { AlbumId = albumB.Id, TrackId = hit.Id },
            new AlbumSongLink { AlbumId = hits.Id, TrackId = hit.Id, TrackNumber = 2 },
        });

        // Missing (the file is gone at a rescan: an unplugged drive looks the same): links kept.
        var moved = hitPath + ".away";
        File.Move(hitPath, moved);
        await library.ScanAsync(new[] { Music });
        Assert.Equal(2, library.AlbumSongLinks.Count);
        Assert.Equal(2, (await persistence.LoadSettingsAsync()).AlbumSongLinks.Count);
        Assert.Equal(2, library.GetAlbumById(albumB.Id)!.EditionTracks.Count);

        // Back: listed on both again.
        File.Move(moved, hitPath);
        await library.ScanAsync(new[] { Music });
        hit = library.Tracks.Single(t => t.FilePath == hitPath);
        Assert.Contains(hit, library.GetAlbumById(albumB.Id)!.EditionTracks);
        Assert.Contains(hit, library.GetAlbumById(hits.Id)!.EditionTracks);

        // Removed from the library on purpose: its links go.
        await library.RemoveTracksAsync(new[] { hit.Id });
        Assert.Empty(library.AlbumSongLinks);
        Assert.Empty((await persistence.LoadSettingsAsync()).AlbumSongLinks);
        Assert.Equal(2, library.GetAlbumById(albumB.Id)!.EditionTracks.Count);
    }

    [Fact]
    public async Task RemovingTheListingAlbum_DropsItsLinks_RemovingOneOfItsSongsDoesNot()
    {
        var (library, persistence, hitPath, introPath) = await LibraryAsync();
        var hit = library.Tracks.Single(t => t.FilePath == hitPath);
        var albumB = AlbumNamed(library, "Album B");
        await library.LinkAlbumSongsAsync(new[] { new AlbumSongLink { AlbumId = albumB.Id, TrackId = hit.Id } });

        await library.RemoveTrackAsync(library.Tracks.Single(t => t.FilePath == introPath).Id);
        Assert.Single(library.AlbumSongLinks);

        await library.RemoveTracksAsync(library.GetAlbumById(albumB.Id)!.Tracks.Select(t => t.Id).ToList());
        Assert.Empty(library.AlbumSongLinks);
        Assert.Empty((await persistence.LoadSettingsAsync()).AlbumSongLinks);
        Assert.Contains(hit, AlbumNamed(library, "Album B - Single").Tracks);
    }

    [Fact]
    public async Task ARenamedAlbum_KeepsItsSongLinks_UnderItsNewKey()
    {
        var (library, persistence, hitPath, _) = await LibraryAsync();
        var hit = library.Tracks.Single(t => t.FilePath == hitPath);
        var albumB = AlbumNamed(library, "Album B");
        await library.LinkAlbumSongsAsync(new[] { new AlbumSongLink { AlbumId = albumB.Id, TrackId = hit.Id, TrackNumber = 5 } });

        foreach (var t in albumB.Tracks) Retag(t.FilePath, "Album B (Deluxe)");
        await library.ScanAsync(new[] { Music });

        var renamed = AlbumNamed(library, "Album B (Deluxe)");
        Assert.NotEqual(albumB.Id, renamed.Id);
        var link = Assert.Single(library.AlbumSongLinks);
        Assert.Equal((renamed.Id, 5), (link.AlbumId, link.TrackNumber));
        Assert.Equal(renamed.Id, Assert.Single((await persistence.LoadSettingsAsync()).AlbumSongLinks).AlbumId);
        Assert.Equal(new[] { "Intro", "Outro", "Hit" }, renamed.EditionTracks.Select(t => t.Title));
        Assert.Equal((1, 5), renamed.PlaceOf(renamed.EditionTracks[2]));
    }
}

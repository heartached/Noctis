using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Noctis.Helpers;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using SkiaSharp;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Discord (Halil, 12-17): Link &amp; Save Space taking a single's only file (its song kept as the
/// album's FLAC) made the single vanish, so those rows started unticked. Now the release stays,
/// listing the kept song (LinkedReleaseAlbums). Real files, a real scan and a real library: the
/// release's facts and cover are kept, it survives restarts, rescans, Clear Artwork Cache and a
/// moved file, it hides with its song and comes back with it, an own copy put back wins, and
/// removing it touches no file and does not bring it back.
/// </summary>
[Collection("ArtistCredit global configuration")]
public class LinkedReleaseTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "NoctisTests", "linked-" + Guid.NewGuid().ToString("N"));

    public LinkedReleaseTests() => ArtistCredit.ResetToDefaults();

    public void Dispose()
    {
        ArtistCredit.ResetToDefaults();
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private string Music => Path.Combine(_root, "music");
    private string Data => Path.Combine(_root, "data");

    private static byte[] Jpeg(SKColor color)
    {
        using var bitmap = new SKBitmap(24, 24);
        bitmap.Erase(color);
        using var data = bitmap.Encode(SKEncodedImageFormat.Jpeg, 90);
        return data.ToArray();
    }

    private static readonly byte[] SingleCover = Jpeg(SKColors.Red);
    private static readonly byte[] AlbumCover = Jpeg(SKColors.Blue);

    private string WriteMp3(string folder, string album, uint number, string title, uint year, string genre, byte[] cover,
        int frames = 40)
    {
        var path = Path.Combine(Music, folder, $"{number:00} {title}.mp3");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var frame = new byte[417];
        frame[0] = 0xFF; frame[1] = 0xFB; frame[2] = 0x90; frame[3] = 0x00;
        using (var fs = File.Create(path))
            for (int i = 0; i < frames; i++) fs.Write(frame, 0, frame.Length);
        using var f = TagLib.File.Create(path);
        f.Tag.Title = title;
        f.Tag.Performers = new[] { "OsamaSon" };
        f.Tag.AlbumArtists = new[] { "OsamaSon" };
        f.Tag.Album = album;
        f.Tag.Track = number;
        f.Tag.Year = year;
        f.Tag.Genres = new[] { genre };
        f.Tag.Copyright = "℗ 2021 Single Records";
        f.Tag.Pictures = new TagLib.IPicture[]
        {
            new TagLib.Picture(new TagLib.ByteVector(cover)) { Type = TagLib.PictureType.FrontCover, MimeType = "image/jpeg" },
        };
        TestTagFiles.Save(f);
        return path;
    }

    private sealed record Lib(LibraryService Library, PersistenceService Persistence, string SinglePath, string AlbumHitPath);

    /// <summary>"Hit - Single" (Hit, 2021, Hyperpop, a red cover) and "Album B" (Hit, Outro;
    /// 2023, Rap, a blue cover). Scanned.</summary>
    private async Task<Lib> LibraryAsync()
    {
        var single = WriteMp3("Single", "Hit - Single", 1, "Hit", 2021, "Hyperpop", SingleCover);
        var albumHit = WriteMp3("Album B", "Album B", 2, "Hit", 2023, "Rap", AlbumCover);
        WriteMp3("Album B", "Album B", 3, "Outro", 2023, "Rap", AlbumCover);
        var persistence = new PersistenceService(Data);
        if (!File.Exists(Path.Combine(Data, "settings.json")))
            await persistence.SaveSettingsAsync(new AppSettings { MusicFolders = { Music } });
        var library = new LibraryService(new MetadataService(), persistence,
            new SqliteLibraryIndexService(persistence), new NoctisAccountLibraryTests.NoOpAudit());
        await library.ScanAsync(new[] { Music });
        if (library.AllTracks.Count != 3) Assert.Fail(ScanMissReport.Describe(library, Music));
        return new Lib(library, persistence, single, albumHit);
    }

    private static Guid SingleId => Track.ComputeAlbumId("OsamaSon", "Hit - Single");

    /// <summary>Link &amp; Save Space's Apply for the single's song: its file to the trash (deleted
    /// here), the album's copy kept.</summary>
    private static async Task<DeleteLinkResult> LinkSingleAsync(Lib lib)
    {
        var single = lib.Library.AllTracks.Single(t => t.FilePath == lib.SinglePath);
        var kept = lib.Library.AllTracks.Single(t => t.FilePath == lib.AlbumHitPath);
        var service = new DuplicateFinderService(lib.Library, (string path, out bool declined) =>
        {
            declined = false;
            File.Delete(path);
            return true;
        });
        return await service.DeleteAndLinkAsync(new[] { single.Id }, new Dictionary<Guid, Guid> { [single.Id] = kept.Id },
            moveLyrics: true, carryExplicit: true);
    }

    private static Album? Kept(ILibraryService library) => library.GetAlbumById(SingleId);

    private static void AssertListed(LibraryService library, string albumHitPath)
    {
        var album = Kept(library);
        Assert.NotNull(album);
        Assert.True(album!.IsLinkedOnly);
        Assert.Empty(album.Tracks);
        var listed = Assert.Single(album.EditionTracks);
        Assert.Same(library.AllTracks.Single(t => t.FilePath == albumHitPath), listed);
        Assert.Contains(library.Albums, a => ReferenceEquals(a, album));
    }

    [Fact]
    public async Task LinkingTheSinglesOnlyFile_KeepsTheSingle_WithItsFacts_ListingTheKeptSong()
    {
        var lib = await LibraryAsync();
        var before = Kept(lib.Library)!;
        Assert.Equal(ReleaseType.Single, before.ReleaseType);

        var result = await LinkSingleAsync(lib);

        Assert.Equal(1, result.Trashed);
        Assert.False(File.Exists(lib.SinglePath));
        AssertListed(lib.Library, lib.AlbumHitPath);
        var album = Kept(lib.Library)!;
        Assert.Equal("Hit - Single", album.Name);
        Assert.Equal("OsamaSon", album.Artist);
        Assert.Equal(2021, album.Year);
        Assert.Equal("Hyperpop", album.Genre);
        Assert.Equal(ReleaseType.Single, album.ReleaseType);
        Assert.Equal("SINGLE", album.ReleaseKindLabel);
        Assert.Equal("℗ 2021 Single Records", album.Copyright);
        Assert.Equal(1, album.TrackCount);
        Assert.True(album.TotalDuration > TimeSpan.Zero);
        // On the artist page and the Albums page; the song is one Track: one row in Songs.
        Assert.Contains(lib.Library.GetAlbumsByArtist("OsamaSon"), a => a.Id == SingleId);
        Assert.Equal(2, lib.Library.Tracks.Count);
        Assert.Single(lib.Library.Tracks, t => t.Title == "Hit");
        // Stored as the owner's library: a kept release with its link.
        var settings = await lib.Persistence.LoadSettingsAsync();
        Assert.Equal(SingleId, Assert.Single(settings.LinkedReleases).AlbumId);
        Assert.Contains(settings.AlbumSongLinks, l => l.AlbumId == SingleId);
    }

    [Fact]
    public async Task TheCover_IsTheSinglesOwn_KeptBeforeTheFileWent_AndComesBackAfterClearArtworkCache()
    {
        var lib = await LibraryAsync();
        var cache = lib.Persistence.GetArtworkPath(SingleId);
        // No cover cached yet (the scan's pass not run, or a cache cleared): it is read from the
        // single's own file before that file goes, not taken from the kept album's song.
        if (File.Exists(cache)) File.Delete(cache);
        await lib.Library.RebuildIndexAsync();

        await LinkSingleAsync(lib);

        var album = Kept(lib.Library)!;
        Assert.Equal(cache, album.ArtworkPath);
        Assert.Equal(SingleCover, File.ReadAllBytes(cache));
        var own = LibraryService.LinkedReleaseCoverPath(lib.Persistence, SingleId);
        Assert.Equal(SingleCover, File.ReadAllBytes(own));

        // Clear Artwork Cache empties artwork/: the next build puts the kept copy back.
        File.Delete(cache);
        await lib.Library.RebuildIndexAsync();
        Assert.Equal(cache, Kept(lib.Library)!.ArtworkPath);
        Assert.Equal(SingleCover, File.ReadAllBytes(cache));
    }

    [Fact]
    public async Task ACachedCover_ThePickedOne_IsWhatIsKept()
    {
        var lib = await LibraryAsync();
        var picked = Jpeg(SKColors.Green);
        lib.Persistence.SaveArtwork(SingleId, picked);

        await LinkSingleAsync(lib);

        Assert.Equal(picked, File.ReadAllBytes(lib.Persistence.GetArtworkPath(SingleId)));
        Assert.Equal(picked, File.ReadAllBytes(LibraryService.LinkedReleaseCoverPath(lib.Persistence, SingleId)));
    }

    [Fact]
    public async Task ItSurvives_ARestartFromTheCache_AFullRebuild_AndARescan()
    {
        var lib = await LibraryAsync();
        await LinkSingleAsync(lib);
        await Task.Delay(300); // the index cache is saved in the background

        // Restart, with the album index cache.
        var reloaded = new LibraryService(new MetadataService(), lib.Persistence,
            new SqliteLibraryIndexService(lib.Persistence), new NoctisAccountLibraryTests.NoOpAudit());
        await reloaded.LoadAsync();
        await reloaded.BackgroundInit;
        AssertListed(reloaded, lib.AlbumHitPath);
        Assert.Equal(2021, Kept(reloaded)!.Year);
        Assert.Equal(ReleaseType.Single, Kept(reloaded)!.ReleaseType);

        // Restart without it.
        File.Delete(Path.Combine(Data, "indexes.json"));
        var rebuilt = new LibraryService(new MetadataService(), lib.Persistence,
            new SqliteLibraryIndexService(lib.Persistence), new NoctisAccountLibraryTests.NoOpAudit());
        await rebuilt.LoadAsync();
        await rebuilt.BackgroundInit;
        AssertListed(rebuilt, lib.AlbumHitPath);

        // A rescan finds no file of the single: it stays.
        await rebuilt.ScanAsync(new[] { Music });
        AssertListed(rebuilt, lib.AlbumHitPath);
        Assert.NotNull(Kept(rebuilt)!.ArtworkPath);
    }

    [Fact]
    public async Task TheKeptSongAway_HidesIt_AndItComesBackWithTheSong()
    {
        var lib = await LibraryAsync();
        await LinkSingleAsync(lib);
        var albumFolder = Path.GetDirectoryName(lib.AlbumHitPath)!;

        // Hide Songs on Disconnected Drives: the drive with the kept song is away.
        await lib.Library.SetOfflineFoldersAsync(new[] { albumFolder });
        Assert.Null(Kept(lib.Library));
        Assert.DoesNotContain(lib.Library.Albums, a => a.Id == SingleId);
        await lib.Library.SetOfflineFoldersAsync(Array.Empty<string>());
        AssertListed(lib.Library, lib.AlbumHitPath);

        // A hidden folder: the same.
        await lib.Library.SetFolderHiddenAsync(albumFolder, true);
        Assert.Null(Kept(lib.Library));
        await lib.Library.SetFolderHiddenAsync(albumFolder, false);
        AssertListed(lib.Library, lib.AlbumHitPath);

        // The kept file deleted outside Noctis: the rescan drops it, the single lists nothing.
        var saved = File.ReadAllBytes(lib.AlbumHitPath);
        File.Delete(lib.AlbumHitPath);
        await lib.Library.ScanAsync(new[] { Music });
        Assert.Null(Kept(lib.Library));
        // Put back (same path): it returns with the song.
        await File.WriteAllBytesAsync(lib.AlbumHitPath, saved);
        await lib.Library.ScanAsync(new[] { Music });
        AssertListed(lib.Library, lib.AlbumHitPath);
    }

    [Fact]
    public async Task TheKeptFileMovedByNoctis_StaysListed_UnderItsNewId()
    {
        var lib = await LibraryAsync();
        await LinkSingleAsync(lib);
        var moved = Path.Combine(Music, "Moved", "02 Hit.mp3");
        Directory.CreateDirectory(Path.GetDirectoryName(moved)!);
        File.Move(lib.AlbumHitPath, moved);

        var remap = await lib.Library.RelocateTracksAsync(new[] { (lib.AlbumHitPath, moved) });

        Assert.Single(remap);
        AssertListed(lib.Library, moved);
        Assert.Contains(lib.Library.AlbumSongLinks, l => l.AlbumId == SingleId && l.TrackId == remap.Values.Single());
    }

    [Fact]
    public async Task TheOwnCopyPutBack_Wins_NoDoubleRelease()
    {
        var lib = await LibraryAsync();
        await LinkSingleAsync(lib);

        // Restored from the Recycle Bin (written again here): the scan finds the own copy.
        WriteMp3("Single", "Hit - Single", 1, "Hit", 2021, "Hyperpop", SingleCover);
        await lib.Library.ScanAsync(new[] { Music });

        var album = Kept(lib.Library)!;
        Assert.False(album.IsLinkedOnly);
        var own = Assert.Single(album.EditionTracks);
        Assert.Equal(lib.SinglePath, own.FilePath);
        Assert.Single(lib.Library.Albums, a => a.Id == SingleId);
    }

    [Fact]
    public async Task RemovingTheKeptSongFromTheLibrary_TakesTheReleaseForGood()
    {
        var lib = await LibraryAsync();
        await LinkSingleAsync(lib);
        var kept = lib.Library.Tracks.Single(t => t.FilePath == lib.AlbumHitPath);

        await lib.Library.RemoveTracksAsync(new[] { kept.Id });

        Assert.Null(Kept(lib.Library));
        Assert.Empty(lib.Library.LinkedReleases);
        Assert.False(File.Exists(LibraryService.LinkedReleaseCoverPath(lib.Persistence, SingleId)));
        Assert.True(File.Exists(lib.AlbumHitPath)); // Keep Files: the file stays
    }

    [Fact]
    public async Task UnlinkingItsLastSong_TakesTheReleaseForGood()
    {
        var lib = await LibraryAsync();
        await LinkSingleAsync(lib);
        var kept = lib.Library.Tracks.Single(t => t.FilePath == lib.AlbumHitPath);

        await lib.Library.UnlinkAlbumSongAsync(SingleId, kept.Id);

        Assert.Null(Kept(lib.Library));
        Assert.Empty(lib.Library.LinkedReleases);
        await lib.Library.RebuildIndexAsync();
        Assert.Null(Kept(lib.Library));
    }

    [AvaloniaFact]
    public async Task RemoveFromLibrary_OnTheRelease_ForgetsIt_TouchesNoFile_AndItDoesNotComeBack()
    {
        var lib = await LibraryAsync();
        await LinkSingleAsync(lib);
        var album = Kept(lib.Library)!;
        var asked = new List<string>();
        var before = LibraryRemovalHelper.ConfirmLinkedReleaseRemoval;
        LibraryRemovalHelper.ConfirmLinkedReleaseRemoval = q => { asked.Add(q); return Task.FromResult(true); };
        try
        {
            Assert.True(await LibraryRemovalHelper.RemoveAlbumsWithPromptAsync(lib.Library, new[] { album }));
        }
        finally { LibraryRemovalHelper.ConfirmLinkedReleaseRemoval = before; }

        Assert.Contains("Hit - Single", Assert.Single(asked));
        Assert.Contains("no file is deleted", asked[0]);
        Assert.Null(Kept(lib.Library));
        Assert.Empty(lib.Library.LinkedReleases);
        Assert.DoesNotContain(lib.Library.AlbumSongLinks, l => l.AlbumId == SingleId);
        // The kept song: its file, its album, its one Track.
        Assert.True(File.Exists(lib.AlbumHitPath));
        Assert.Equal(2, lib.Library.GetAlbumById(Track.ComputeAlbumId("OsamaSon", "Album B"))!.Tracks.Count);
        // Not back after a rescan or a restart.
        await lib.Library.ScanAsync(new[] { Music });
        Assert.Null(Kept(lib.Library));
        var reloaded = new LibraryService(new MetadataService(), lib.Persistence,
            new SqliteLibraryIndexService(lib.Persistence), new NoctisAccountLibraryTests.NoOpAudit());
        await reloaded.LoadAsync();
        await reloaded.BackgroundInit;
        Assert.Null(Kept(reloaded));
    }

    [Fact]
    public async Task DuplicatesMode_DeletingAWholeGroup_LinksNothing_AndTheReleaseGoesAsBefore()
    {
        var lib = await LibraryAsync();
        var single = lib.Library.AllTracks.Single(t => t.FilePath == lib.SinglePath);
        var service = new DuplicateFinderService(lib.Library, (string path, out bool declined) =>
        {
            declined = false;
            File.Delete(path);
            return true;
        });

        // No copy is kept in its stead (the Duplicates mode with no Keep in the group).
        await service.DeleteAndLinkAsync(new[] { single.Id }, new Dictionary<Guid, Guid>(), moveLyrics: false);

        Assert.Null(Kept(lib.Library));
        Assert.Empty(lib.Library.LinkedReleases);
    }

    [Fact]
    public async Task ATrashThatRefuses_KeepsTheReleaseAsItWas_NoRecord()
    {
        var lib = await LibraryAsync();
        var single = lib.Library.AllTracks.Single(t => t.FilePath == lib.SinglePath);
        var kept = lib.Library.AllTracks.Single(t => t.FilePath == lib.AlbumHitPath);
        var service = new DuplicateFinderService(lib.Library, (string path, out bool declined) => { declined = false; return false; });

        await service.DeleteAndLinkAsync(new[] { single.Id }, new Dictionary<Guid, Guid> { [single.Id] = kept.Id }, moveLyrics: true);

        Assert.True(File.Exists(lib.SinglePath));
        Assert.False(Kept(lib.Library)!.IsLinkedOnly);
        Assert.Empty(lib.Library.LinkedReleases);
    }

    [AvaloniaFact]
    public async Task TheAlbumPage_ListsAndPlaysTheKeptSong_HidesTheFileActions_AndARelatedTileOpensIt()
    {
        var lib = await LibraryAsync();
        await LinkSingleAsync(lib);
        var album = Kept(lib.Library)!;
        var player = new PlayerViewModel(new FakeAudioPlayer(), lib.Library, lib.Persistence, new FakeAnimatedCoverService());
        var page = new AlbumDetailViewModel(album, player, lib.Persistence, lib.Library, new SidebarViewModel(lib.Persistence, lib.Library),
            new AlbumAddSongs282Tests.AlbumPageLastFm());
        for (var i = 0; i < 20; i++) Dispatcher.UIThread.RunJobs();

        Assert.False(page.HasOwnFiles);
        Assert.Equal(new[] { "Hit" }, page.Tracks.Select(t => t.Title));
        // File actions do nothing (hidden in the menu); nothing opens, nothing is retagged.
        await page.OpenAlbumMetadataCommand.ExecuteAsync(null);
        page.ShowAlbumInExplorerCommand.Execute(null);

        // From another album's page, its tile plays its song and opens it.
        var albumB = lib.Library.GetAlbumById(Track.ComputeAlbumId("OsamaSon", "Album B"))!;
        var other = new AlbumDetailViewModel(albumB, player, lib.Persistence, lib.Library, new SidebarViewModel(lib.Persistence, lib.Library),
            new AlbumAddSongs282Tests.AlbumPageLastFm());
        Assert.True(other.HasOwnFiles);
        Album? opened = null;
        other.AlbumOpenRequested += (_, a) => opened = a;
        other.OpenRelatedAlbumCommand.Execute(album);
        Assert.Same(album, opened);
        other.PlayRelatedAlbumCommand.Execute(album);
        Assert.Equal("Hit", player.CurrentTrack?.Title);
        Assert.Equal(lib.AlbumHitPath, player.CurrentTrack?.FilePath);
    }

    [AvaloniaFact]
    public async Task TheAlbumsPagesMenu_PlaysFavouritesAndSnoozesTheListedSong_AndItsFileActionsDoNothing()
    {
        var lib = await LibraryAsync();
        await LinkSingleAsync(lib);
        var album = Kept(lib.Library)!;
        var kept = lib.Library.Tracks.Single(t => t.FilePath == lib.AlbumHitPath);
        var persistence = new TestPersistenceService();
        var player = new PlayerViewModel(new FakeAudioPlayer(), lib.Library, lib.Persistence, new FakeAnimatedCoverService());
        var settings = new SettingsViewModel(persistence, lib.Library, new FakeHistoryLog());
        var vm = new LibraryAlbumsViewModel(lib.Library, player, new SidebarViewModel(lib.Persistence, lib.Library), settings);

        vm.PlayAlbumCommand.Execute(album);
        Assert.Same(kept, player.CurrentTrack);

        await vm.ToggleAlbumFavoritesCommand.ExecuteAsync(album);
        Assert.True(kept.IsFavorite);
        Assert.True(album.IsAllTracksFavorite);

        await vm.SnoozeAlbumForMonthCommand.ExecuteAsync(album);
        Assert.True(kept.IsSnoozed);

        // Nothing of its own to edit, convert, scan, send or show: no dialog, no exception.
        await vm.OpenMetadataCommand.ExecuteAsync(album);
        await vm.ConvertAlbumCommand.ExecuteAsync(album);
        await vm.ScanAlbumReplayGainCommand.ExecuteAsync(album);
        await vm.SendAlbumToFolderCommand.ExecuteAsync(album);
        await vm.DiscogsGenresAlbumCommand.ExecuteAsync(album);
        vm.ShowInExplorerCommand.Execute(album);
        Assert.True(File.Exists(lib.AlbumHitPath));
    }

    [Fact]
    public void TheAlbum_TakesItsFactsFromTheKeptRelease_AndItsQualityAndFavouriteFromTheListedSongs()
    {
        var song = new Track { Id = Guid.NewGuid(), Title = "Hit", Codec = "FLAC", BitsPerSample = 16, SampleRate = 44100, IsFavorite = true };
        var album = new Album
        {
            Id = Guid.NewGuid(),
            Tracks = new List<Track>(),
            EditionTracks = new List<Track> { song },
            LinkedTracks = new List<Track> { song },
            LinkedRelease = new LinkedRelease
            {
                ReleaseType = ReleaseType.EP, IsExplicit = true, ReleaseDate = "2021-05-14",
                Copyright = "℗ 2021 X", Label = "Label X", IsCompilation = false,
            },
        };
        Assert.True(album.IsLinkedOnly);
        Assert.Equal(ReleaseType.EP, album.ReleaseType);
        Assert.True(album.IsExplicit);
        Assert.Equal("May 14, 2021", album.ReleaseDateFormatted);
        Assert.Equal("Label X", album.RecordLabel);
        Assert.Equal("℗ 2021 X", album.Copyright);
        Assert.True(album.IsAllTracksFavorite);
        Assert.Same(song, Assert.Single(album.ActionTracks));
        Assert.Equal(song.AudioQualityBadge, album.AudioQualityBadge);
        // An album of its own files is unchanged.
        var normal = new Album { Tracks = new List<Track> { song } };
        Assert.False(normal.IsLinkedOnly);
        Assert.Same(normal.Tracks, normal.ActionTracks);
    }

    [Fact]
    public void TheStoredRelease_KeepsMembersANewerNoctisWrote_AndStaysOutOfSettingsExport()
    {
        var json = """{"linkedReleases":[{"albumId":"8b5a5a1e-6f5e-4b8e-9d2e-111111111111","name":"Hit - Single","futureField":{"a":1}}],"someNewerSetting":true}""";
        var settings = JsonSerializer.Deserialize<AppSettings>(json, PersistenceService.JsonOptions)!;
        var release = Assert.Single(settings.LinkedReleases);
        Assert.Equal("Hit - Single", release.Name);
        var back = JsonSerializer.Serialize(settings, PersistenceService.JsonOptions);
        Assert.Contains("futureField", back);
        Assert.Contains("someNewerSetting", back);

        Assert.DoesNotContain(nameof(AppSettings.LinkedReleases), SettingsTransfer.TransferableNames);
    }
}

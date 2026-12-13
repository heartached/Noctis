using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Noctis.Helpers;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// GitHub #282 "Give me a button to add songs to this album": the album page's Add Songs pill
/// opens the Add Songs picker in its album form (similar names suggested, any song searchable,
/// ticks, "Add 3 songs"), and the picked songs move into the album through Move to Album's own
/// path; an album left without songs is gone everywhere.
/// </summary>
[Collection("ArtistCredit global configuration")]
public class AlbumAddSongs282Tests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "NoctisTests", Guid.NewGuid().ToString("N"));

    public AlbumAddSongs282Tests() => ArtistCredit.ResetToDefaults();

    public void Dispose()
    {
        ArtistCredit.ResetToDefaults();
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private static Track T(string title, string album, string artist = "The Weeknd", int number = 1) => new()
    {
        Id = Guid.NewGuid(),
        Title = title,
        Album = album,
        Artist = artist,
        AlbumArtist = artist,
        TrackNumber = number,
        AlbumId = Track.ComputeAlbumId(artist, album),
        FilePath = TestPaths.Primary("Music", album, $"{number:00} {title}.mp3"),
    };

    private static Album AlbumOf(params Track[] tracks) => new()
    {
        Id = tracks[0].AlbumId, Name = tracks[0].Album, Artist = tracks[0].AlbumArtist, Tracks = tracks.ToList(),
    };

    /// <summary>The issue's example library: "After Hours" with "Blinding Lights", the single
    /// "Blinding Lights: Afro Remix", "After Hours Deluxe Version" with one song, and others.</summary>
    private static (Album AfterHours, Track Remix, Track Deluxe, Track Other, List<Track> Library) Issue()
    {
        var album = AlbumOf(T("Alone Again", "After Hours", number: 1), T("Blinding Lights", "After Hours", number: 9));
        var remix = T("Blinding Lights: Afro Remix", "Blinding Lights: Afro Remix");
        var deluxe = T("Song XYZ", "After Hours Deluxe Version", number: 15);
        var other = T("Yellow", "Parachutes", "Coldplay", 5);
        return (album, remix, deluxe, other, new List<Track>(album.Tracks) { other, deluxe, remix });
    }

    private static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 300 && !done(); i++) await Task.Delay(10);
        Assert.True(done(), "timed out");
    }

    // ── The picker's album form ──

    [Fact]
    public async Task Picker_SuggestsTheIssuesExamples_OffTheUiThread_NeverTheAlbumsOwnSongs()
    {
        var (album, remix, deluxe, _, library) = Issue();
        using var vm = new AddSongsDialogViewModel(library, album);

        Assert.True(vm.IsAlbumMode);
        Assert.Equal(Loc.T("AlbumAddSongs.TitleFor", "After Hours"), vm.Title);
        Assert.Equal(Loc.T("AlbumAddSongs.AlbumSongCount", 2), vm.Subtitle);
        Assert.False(vm.IsShuffleMode);
        await vm.Pending;

        Assert.True(vm.IsSuggestionMode);
        Assert.False(vm.IsWorking);
        Assert.Equal(new[] { remix, deluxe }, vm.Results.Select(r => r.Track));
        // Each row names the album the song is on now (the one it would leave).
        Assert.Equal("The Weeknd · After Hours Deluxe Version", vm.Results[1].Detail);
        Assert.Equal(Loc.T("AlbumAddSongs.MoveNote"), vm.FooterNote);
    }

    [Fact]
    public async Task Picker_SearchFindsAnyOtherSong_ButNotTheAlbumsOwn()
    {
        var (album, _, _, other, library) = Issue();
        using var vm = new AddSongsDialogViewModel(library, album);
        await vm.Pending;

        vm.SearchText = "yellow";
        await Until(() => !vm.IsWorking && vm.Results.Count == 1 && vm.Results[0].Track == other);
        Assert.False(vm.IsSuggestionMode);

        vm.SearchText = "alone again"; // on the album already
        await Until(() => !vm.IsWorking && vm.Results.Count == 0);
        Assert.True(vm.ShowNoResults);

        vm.SearchText = "";
        await Until(() => vm.IsSuggestionMode && vm.Results.Count == 2);
    }

    [Fact]
    public async Task Picker_CountsTheTicks_AddNSongs_InTickOrder()
    {
        var (album, remix, deluxe, _, library) = Issue();
        using var vm = new AddSongsDialogViewModel(library, album);
        await vm.Pending;
        IReadOnlyList<Track>? chosen = null;
        vm.SongsChosen += (_, t) => chosen = t;

        Assert.Equal(Loc.T("AddSongs.Add"), vm.AddButtonText);
        vm.ToggleSelectCommand.Execute(vm.Results.Single(r => r.Track == deluxe));
        Assert.Equal(Loc.T("AlbumAddSongs.AddOne"), vm.AddButtonText);
        vm.ToggleSelectCommand.Execute(vm.Results.Single(r => r.Track == remix));
        Assert.Equal(Loc.T("AlbumAddSongs.AddCount", 2), vm.AddButtonText);
        Assert.Equal(Loc.T("AddSongs.SelectedCount", 2), vm.SelectionText);
        vm.AddCommand.Execute(null);

        Assert.Equal(new[] { deluxe, remix }, chosen);
    }

    [Fact]
    public async Task Picker_NoSimilarNames_SaysSo_AndClosingStopsTheWork()
    {
        var album = AlbumOf(T("Zzyzx Road", "Mojave"));
        using var vm = new AddSongsDialogViewModel(new List<Track>(album.Tracks) { T("Yellow", "Parachutes", "Coldplay") }, album);
        await vm.Pending;
        Assert.True(vm.ShowNoSuggestions);
        Assert.Empty(vm.Results);

        var big = Enumerable.Range(0, 200_000).Select(i => T($"Song {i}", $"Album {i % 500}", $"A{i % 50}")).ToList();
        var vm2 = new AddSongsDialogViewModel(big, album);
        vm2.CancelWork();
        await vm2.Pending; // ends without throwing, nothing shown
        Assert.True(vm2.IsWorking || vm2.Results.Count == 0);
    }

    [Fact]
    public void Picker_PlaylistForm_Unchanged()
    {
        var song = T("Song", "Album");
        var vm = new AddSongsDialogViewModel(new[] { song }, Array.Empty<Guid>(), "Road Trip");
        Assert.False(vm.IsAlbumMode);
        Assert.Equal(string.Empty, vm.FooterNote);
        Assert.Equal("The Weeknd", vm.Results[0].Detail); // artist only, as before
        vm.ToggleSelectCommand.Execute(vm.Results[0]);
        Assert.Equal(Loc.T("AddSongs.AddCount", 1), vm.AddButtonText);
    }

    // ── The flow: Move to Album's own move ──

    [AvaloniaFact]
    public async Task Flow_MovesThePicksIntoTheAlbum_ByMoveToAlbumsPath_WithItsSpelling()
    {
        var (album, remix, deluxe, _, library) = Issue();
        album.Name = "AFTER HOURS"; // the album's display name; the move writes the songs' own spelling
        var lib = new FakeLibraryService { MoveResult = new AlbumGroupResult(album.Id, 2, new[] { "x.mp3" }) };
        lib.TrackList.AddRange(library);
        ConfirmationRequest? notice = null;

        var result = await AddSongsToAlbumFlow.RunAsync(album, lib,
            async vm =>
            {
                await vm.Pending;
                foreach (var row in vm.Results.ToList()) vm.ToggleSelectCommand.Execute(row);
                vm.AddCommand.Execute(null);
            },
            r => { notice = r; return Task.FromResult(new ConfirmationResult(true, false)); });

        var call = Assert.Single(lib.MoveCalls);
        Assert.Equal(new[] { remix, deluxe }, call.Tracks);
        Assert.Equal(("After Hours", "The Weeknd"), (call.Album, call.AlbumArtist));
        Assert.Equal(2, result!.Grouped);
        Assert.Equal(Loc.T("AlbumDetail.AddSongs"), notice!.Title);
        Assert.Equal(new[] { "x.mp3" }, notice.Details);
    }

    [AvaloniaFact]
    public async Task Flow_CancelledOrNothingTicked_MovesNothing_AndUnknownAlbumHasNoAddSongs()
    {
        var (album, _, _, _, library) = Issue();
        var lib = new FakeLibraryService();
        lib.TrackList.AddRange(library);

        Assert.Null(await AddSongsToAlbumFlow.RunAsync(album, lib,
            vm => { vm.CancelCommand.Execute(null); return Task.CompletedTask; },
            _ => throw new InvalidOperationException("no notice expected")));
        Assert.Empty(lib.MoveCalls);

        var unknown = AlbumOf(new Track { Id = Guid.NewGuid(), Title = "x", Album = "Unknown Album", AlbumArtist = "Unknown Artist" });
        Assert.False(AddSongsToAlbumFlow.CanAddTo(unknown));
        Assert.False(AddSongsToAlbumFlow.CanAddTo(new Album { Name = "Empty" }));
        Assert.True(AddSongsToAlbumFlow.CanAddTo(album));
    }

    // ── End to end on real files: the album page, the emptied albums, the tags ──

    private string Music => Path.Combine(_root, "music");

    private string WriteMp3(string relativePath, string title, string album, string artist, uint track)
    {
        var path = Path.Combine(Music, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var frame = new byte[417];
        frame[0] = 0xFF; frame[1] = 0xFB; frame[2] = 0x90; frame[3] = 0x00;
        using (var fs = File.Create(path))
            for (int i = 0; i < 40; i++) fs.Write(frame, 0, frame.Length);
        using var f = TagLib.File.Create(path);
        f.Tag.Title = title;
        f.Tag.Performers = new[] { artist };
        f.Tag.AlbumArtists = new[] { artist };
        f.Tag.Album = album;
        f.Tag.Track = track;
        f.Tag.Year = 2020;
        TestTagFiles.Save(f);
        return path;
    }

    [AvaloniaFact]
    public async Task EndToEnd_AlbumPageShowsTheNewSongs_EmptiedAlbumsAreGoneEverywhere_FilesSayTheAlbum()
    {
        WriteMp3(Path.Combine("After Hours", "01.mp3"), "Alone Again", "After Hours", "The Weeknd", 1);
        WriteMp3(Path.Combine("After Hours", "09.mp3"), "Blinding Lights", "After Hours", "The Weeknd", 9);
        var remixFile = WriteMp3(Path.Combine("Single", "01.mp3"), "Blinding Lights: Afro Remix", "Blinding Lights: Afro Remix", "The Weeknd", 1);
        var deluxeFile = WriteMp3(Path.Combine("Deluxe", "15.mp3"), "Song XYZ", "After Hours Deluxe Version", "The Weeknd", 15);
        WriteMp3(Path.Combine("Coldplay", "05.mp3"), "Yellow", "Parachutes", "Coldplay", 5);

        var persistence = new PersistenceService(Path.Combine(_root, "data"));
        await persistence.SaveSettingsAsync(new AppSettings { MusicFolders = { Music } });
        var library = new LibraryService(new MetadataService(), persistence,
            new SqliteLibraryIndexService(persistence), new NoctisAccountLibraryTests.NoOpAudit());
        await library.ScanAsync(new[] { Music });
        if (library.AllTracks.Count != 5) Assert.Fail(ScanMissReport.Describe(library, Music));

        var afterHours = library.Albums.Single(a => a.Name == "After Hours");
        var deluxeAlbum = library.Albums.Single(a => a.Name == "After Hours Deluxe Version");
        var player = new PlayerViewModel(new FakeAudioPlayer(), library, persistence, new FakeAnimatedCoverService());
        var sidebar = new SidebarViewModel(persistence, library);
        var page = new AlbumDetailViewModel(afterHours, player, persistence, library, sidebar, new AlbumPageLastFm());
        var deluxePage = new AlbumDetailViewModel(deluxeAlbum, player, persistence, library, sidebar, new AlbumPageLastFm());
        var deluxeBack = 0;
        deluxePage.BackRequested += (_, _) => deluxeBack++;
        Assert.True(page.CanAddSongs);

        // The page's Add Songs runs the real flow with the picker answered here.
        page.OpenAddSongs = album => AddSongsToAlbumFlow.RunAsync(album, library,
            async vm =>
            {
                await vm.Pending;
                foreach (var row in vm.Results.ToList()) vm.ToggleSelectCommand.Execute(row);
                vm.AddCommand.Execute(null);
            },
            _ => throw new InvalidOperationException("every file is writable"));
        await page.AddSongsCommand.ExecuteAsync(null);
        for (var i = 0; i < 20; i++) Dispatcher.UIThread.RunJobs();

        // The album page lists the new songs at once.
        Assert.Equal(4, page.Tracks.Count);
        Assert.Contains(page.Tracks, t => t.FilePath == remixFile);
        Assert.Contains(page.Tracks, t => t.FilePath == deluxeFile);
        // The albums they left had no other song: gone from the library's albums, the artist's
        // albums and by id (the Albums grid, artist page, Home and search all read these).
        Assert.DoesNotContain(library.Albums, a => a.Name is "After Hours Deluxe Version" or "Blinding Lights: Afro Remix");
        Assert.DoesNotContain(library.GetAlbumsByArtist("The Weeknd"), a => a.Name != "After Hours");
        Assert.Null(library.GetAlbumById(deluxeAlbum.Id));
        Assert.Equal(2, library.Albums.Count);
        // A page still open on the emptied album no longer shows it: it follows its song, as
        // after a rename (RefreshFromLibrary), or goes back.
        Assert.True(deluxeBack == 1 || deluxePage.Album.Id == afterHours.Id);
        Assert.NotEqual("After Hours Deluxe Version", deluxePage.Album.Name);
        // The files say so (Move to Album's tags: album, album artist, numbering after track 9).
        using (var f = TagLib.File.Create(deluxeFile))
            Assert.Equal(("After Hours", "The Weeknd"), (f.Tag.Album, f.Tag.AlbumArtists.Single()));
        using (var f = TagLib.File.Create(remixFile))
            Assert.Equal("After Hours", f.Tag.Album);
        Assert.Equal(new uint[] { 10, 11 }, new[] { remixFile, deluxeFile }.Select(p => { using var f = TagLib.File.Create(p); return f.Tag.Track; }).OrderBy(n => n));

        page.Dispose();
        deluxePage.Dispose();
    }

    // ── The page ──

    [Fact]
    public void Views_WireAddSongs_PillAfterAddToQueue_AndTheMenuRow()
    {
        var xaml = File.ReadAllText(Path.Combine(RepoRoot(), "src", "Noctis", "Views", "AlbumDetailView.axaml"));
        var queue = xaml.IndexOf("Command=\"{Binding AddAlbumToQueueCommand}\"", StringComparison.Ordinal);
        var pill = xaml.IndexOf("x:Name=\"AddSongsButton\"", StringComparison.Ordinal);
        Assert.True(queue > 0 && pill > queue, "the pill follows Add to Queue");
        Assert.Equal(2, CountOf(xaml, "Command=\"{Binding AddSongsCommand}\""));
        Assert.Equal(2, CountOf(xaml, "IsVisible=\"{Binding CanAddSongs}\""));
    }

    private static int CountOf(string s, string part)
    {
        var n = 0;
        for (var i = s.IndexOf(part, StringComparison.Ordinal); i >= 0; i = s.IndexOf(part, i + part.Length, StringComparison.Ordinal)) n++;
        return n;
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Noctis.sln"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Noctis.sln not found");
    }

    internal sealed class AlbumPageLastFm : ILastFmService
    {
        public bool IsAuthenticated => false;
        public string? Username => null;
        public void Configure(string? sessionKey) { }
        public Task<string> GetAuthUrlAsync() => Task.FromResult(string.Empty);
        public Task<bool> CompleteAuthAsync() => Task.FromResult(false);
        public string? GetSessionKey() => null;
        public void Logout() { }
        public Task ScrobbleAsync(Track track, DateTime startedAt) => Task.CompletedTask;
        public Task UpdateNowPlayingAsync(Track track) => Task.CompletedTask;
        public Task<string?> GetAlbumDescriptionAsync(string a, string b, System.Threading.CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task<string?> GetAlbumDescriptionFullAsync(string a, string b, System.Threading.CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task SetAlbumDescriptionOverrideAsync(string a, string b, string? d, System.Threading.CancellationToken ct = default) => Task.CompletedTask;
        public Task ClearAlbumDescriptionOverrideAsync(string a, string b, System.Threading.CancellationToken ct = default) => Task.CompletedTask;
    }
}

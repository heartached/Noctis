using Noctis.Helpers;
using Noctis.Models;
using Noctis.Services;
using Noctis.Services.Lyrics;
using Noctis.ViewModels;
using Xunit;

namespace Noctis.Tests;

[CollectionDefinition(nameof(LyricsFolderTests), DisableParallelization = true)]
public sealed class LyricsFolderCollection { }

/// <summary>The lyrics location modes: the locator, the writer's target and the move of existing files.</summary>
[Collection(nameof(LyricsFolderTests))]
public class LyricsFolderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "noctis-lf-" + Guid.NewGuid().ToString("N"));
    private readonly string _library;
    private readonly string _lyrics;
    private readonly string _dance;
    private readonly string _hiphop;
    private readonly string _audio;

    public LyricsFolderTests()
    {
        _library = Path.Combine(_root, "music");
        _dance = Path.Combine(_library, "Dance");
        _hiphop = Path.Combine(_library, "Hip Hop en Rap");
        _lyrics = Path.Combine(_root, "lyrics");
        Directory.CreateDirectory(_dance);
        Directory.CreateDirectory(_hiphop);
        _audio = Path.Combine(_dance, "Artist - Title.mp3");
        File.WriteAllText(_audio, "x");
        Reset();
    }

    public void Dispose()
    {
        Reset();
        try { Directory.Delete(_root, recursive: true); } catch { /* temp */ }
    }

    private static void Reset()
    {
        LyricsSidecarLocator.Mode = LyricsLocationMode.Beside;
        LyricsSidecarLocator.Folder = string.Empty;
        LyricsSidecarLocator.SubfolderName = LyricsSidecarLocator.DefaultSubfolderName;
        LyricsSidecarLocator.MusicRoots = Array.Empty<string>();
    }

    private void Use(LyricsLocationMode mode)
    {
        LyricsSidecarLocator.Mode = mode;
        LyricsSidecarLocator.Folder = _lyrics;
        LyricsSidecarLocator.MusicRoots = new[] { _library };
    }

    [Fact]
    public void Beside_WritesBesideTheSong_AndStillReadsTheSubfolder()
    {
        Assert.Equal(Path.ChangeExtension(_audio, ".lrc"), LyricsSidecarLocator.PathFor(_audio, ".lrc"));
        // Beside first; the subfolder after it, so lyrics moved there earlier are still found.
        Assert.Equal(new[] { _dance, Path.Combine(_dance, "lyrics") }, LyricsSidecarLocator.SearchDirectories(_audio));
    }

    [Fact]
    public void Subfolder_IsInsideEachSongsOwnFolder()
    {
        LyricsSidecarLocator.Mode = LyricsLocationMode.Subfolder;

        Assert.Equal(Path.Combine(_dance, "lyrics", "Artist - Title.lrc"), LyricsSidecarLocator.PathFor(_audio, ".lrc"));
        var other = Path.Combine(_hiphop, "A - B.mp3");
        Assert.Equal(Path.Combine(_hiphop, "lyrics", "A - B.lrc"), LyricsSidecarLocator.PathFor(other, ".lrc"));
        Assert.Equal(new[] { Path.Combine(_dance, "lyrics"), _dance }, LyricsSidecarLocator.SearchDirectories(_audio));
    }

    [Theory]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("CON")]
    [InlineData("nul.txt")]
    [InlineData("lyrics.")]
    [InlineData("ly:rics")]
    public void Subfolder_NameThatIsNotOnePlainFolderName_FallsBackToTheDefault(string name)
    {
        LyricsSidecarLocator.Mode = LyricsLocationMode.Subfolder;
        LyricsSidecarLocator.SubfolderName = name;

        Assert.False(LyricsSidecarLocator.IsPlainName(name));
        Assert.Equal(Path.Combine(_dance, "lyrics"), LyricsSidecarLocator.WriteDirectory(_audio));
    }

    [Fact]
    public void Subfolder_APlainNameIsTaken_Trimmed()
    {
        LyricsSidecarLocator.Mode = LyricsLocationMode.Subfolder;
        LyricsSidecarLocator.SubfolderName = "  .lyrics  ";

        Assert.Equal(Path.Combine(_dance, ".lyrics"), LyricsSidecarLocator.WriteDirectory(_audio));
    }

    [Fact]
    public void CentralMirrored_KeepsEachGenreApart_SoSameNamedSongsNeverShareAFile()
    {
        Use(LyricsLocationMode.CentralMirrored);

        Assert.Equal(Path.Combine(_lyrics, "Dance", "Artist - Title.lrc"), LyricsSidecarLocator.PathFor(_audio, ".lrc"));
        Assert.Equal(Path.Combine(_lyrics, "Hip Hop en Rap", "A - B.lrc"), LyricsSidecarLocator.PathFor(Path.Combine(_hiphop, "A - B.mp3"), ".lrc"));
        // "01 Intro" in two albums: two different lyrics files.
        Assert.NotEqual(
            LyricsSidecarLocator.PathFor(Path.Combine(_dance, "01 Intro.flac"), ".lrc"),
            LyricsSidecarLocator.PathFor(Path.Combine(_hiphop, "01 Intro.flac"), ".lrc"));
    }

    [Fact]
    public void CentralMirrored_SongOutsideEveryMusicFolder_KeepsItsLyricsBesideIt()
    {
        Use(LyricsLocationMode.CentralMirrored);
        var elsewhere = Path.Combine(_root, "other", "X - Y.mp3");
        var sibling = Path.Combine(_root, "musicbox", "X - Y.mp3"); // shares the root's name as a prefix only

        // No folder to mirror: in the central folder they would all land in one heap.
        Assert.Equal(Path.ChangeExtension(elsewhere, ".lrc"), LyricsSidecarLocator.PathFor(elsewhere, ".lrc"));
        Assert.Equal(Path.ChangeExtension(sibling, ".lrc"), LyricsSidecarLocator.PathFor(sibling, ".lrc"));
    }

    [Fact]
    public void CentralMode_WithoutAFolder_StaysBesideTheSong()
    {
        LyricsSidecarLocator.Mode = LyricsLocationMode.CentralMirrored;
        LyricsSidecarLocator.MusicRoots = new[] { _library };

        Assert.Equal(Path.ChangeExtension(_audio, ".lrc"), LyricsSidecarLocator.PathFor(_audio, ".lrc"));
    }

    [Fact]
    public void AStoredModeThatNoLongerExists_ReadsAsBeside()
    {
        Assert.Equal(LyricsLocationMode.Beside, LyricsSidecarLocator.ParseMode("CentralFlat"));
        Assert.Equal(LyricsLocationMode.Beside, LyricsSidecarLocator.ParseMode(null));
        Assert.Equal(LyricsLocationMode.Beside, LyricsSidecarLocator.ParseMode("7"));
        Assert.Equal(LyricsLocationMode.Subfolder, LyricsSidecarLocator.ParseMode("subfolder"));
    }

    /// <summary>The standalone server sets the location once at start, from the stored settings.</summary>
    [Fact]
    public void Configure_TakesTheStoredSettings_AndFallsBackOnAnythingUnusable()
    {
        LyricsSidecarLocator.Configure("CentralMirrored", "words", _lyrics, new[] { _library, " " });
        Assert.Equal(LyricsLocationMode.CentralMirrored, LyricsSidecarLocator.Mode);
        Assert.Equal("words", LyricsSidecarLocator.SubfolderName);
        Assert.Equal(new[] { _library }, LyricsSidecarLocator.MusicRoots);
        Assert.Equal(Path.Combine(_lyrics, "Dance", "Artist - Title.lrc"), LyricsSidecarLocator.PathFor(_audio, ".lrc"));

        LyricsSidecarLocator.Configure("CentralFlat", "a/b", null, null);
        Assert.Equal(LyricsLocationMode.Beside, LyricsSidecarLocator.Mode);
        Assert.Equal("lyrics", LyricsSidecarLocator.SubfolderName);
        Assert.Equal(string.Empty, LyricsSidecarLocator.Folder);
        Assert.Empty(LyricsSidecarLocator.MusicRoots);
    }

    [Fact]
    public void ForWrite_KeepsAnExistingFileWhereItIs_AndCreatesNoFolder()
    {
        Use(LyricsLocationMode.CentralMirrored);
        var beside = Path.ChangeExtension(_audio, ".lrc");
        File.WriteAllText(beside, "old");
        Assert.Equal(beside, LyricsSidecarLocator.ForWrite(_audio, ".lrc"));

        // Asking where a file would go must not make the folder: a tag edit with no lyrics
        // used to leave an empty lyrics folder in every album it touched.
        File.Delete(beside);
        LyricsSidecarLocator.Mode = LyricsLocationMode.Subfolder;
        var wanted = LyricsSidecarLocator.ForWrite(_audio, ".lrc");
        Assert.Equal(Path.Combine(_dance, "lyrics", "Artist - Title.lrc"), wanted);
        Assert.False(Directory.Exists(Path.Combine(_dance, "lyrics")));
        LyricsSidecarLocator.EnsureDirectory(wanted);
        Assert.True(Directory.Exists(Path.Combine(_dance, "lyrics")));
    }

    /// <summary>Only lyrics folders are made. A song whose own folder is gone (deleted, drive
    /// unplugged) gets no folder back: the write fails as before, and so does a subfolder in it.</summary>
    [Fact]
    public void EnsureDirectory_NeverCreatesASongsOwnFolder()
    {
        var gone = Path.Combine(_library, "Gone", "X - Y.mp3");

        LyricsSidecarLocator.EnsureDirectory(LyricsSidecarLocator.PathFor(gone, ".lrc"));
        Assert.False(Directory.Exists(Path.Combine(_library, "Gone")));

        LyricsSidecarLocator.Mode = LyricsLocationMode.Subfolder;
        LyricsSidecarLocator.EnsureDirectory(LyricsSidecarLocator.PathFor(gone, ".lrc"));
        Assert.False(Directory.Exists(Path.Combine(_library, "Gone")));

        // The central folder mirrors the music folders: that copy is the app's own to make.
        Use(LyricsLocationMode.CentralMirrored);
        LyricsSidecarLocator.EnsureDirectory(LyricsSidecarLocator.PathFor(gone, ".lrc"));
        Assert.True(Directory.Exists(Path.Combine(_lyrics, "Gone")));
        Assert.False(Directory.Exists(Path.Combine(_library, "Gone")));
    }

    /// <summary>Back to Beside while a song's folder is gone: its lyrics stay where they are.</summary>
    [Fact]
    public void Move_ToASongFolderThatIsGone_SkipsInsteadOfRecreatingIt()
    {
        Use(LyricsLocationMode.Beside);
        var gone = Path.Combine(_library, "Gone", "X - Y.mp3");
        var central = Path.Combine(_lyrics, "Gone");
        Directory.CreateDirectory(central);
        File.WriteAllText(Path.Combine(central, "X - Y.lrc"), "kept");

        var (moved, skipped) = SettingsViewModel.MoveLyricsFilesToLocation(new[] { gone },
            new AppWrittenSidecarRegistry(Path.Combine(_root, "registry.json")));

        Assert.Equal((0, 1), (moved, skipped));
        Assert.Equal("kept", File.ReadAllText(Path.Combine(central, "X - Y.lrc")));
        Assert.False(Directory.Exists(Path.Combine(_library, "Gone")));
    }

    [Fact]
    public void ChangingTheMode_NeverHidesLyricsAlreadyOnDisk()
    {
        Use(LyricsLocationMode.Subfolder);
        var inSubfolder = Path.Combine(_dance, "lyrics", "Artist - Title.lrc");
        Directory.CreateDirectory(Path.GetDirectoryName(inSubfolder)!);
        File.WriteAllText(inSubfolder, "sub");

        foreach (var mode in Enum.GetValues<LyricsLocationMode>())
        {
            LyricsSidecarLocator.Mode = mode;
            Assert.Contains(inSubfolder, LyricsSidecarLocator.CandidatePaths(_audio, ".lrc"));
            Assert.Equal(inSubfolder, LyricsSidecarLocator.ForWrite(_audio, ".lrc"));
        }

        // The same for a file in the central folder, while that folder is still set.
        File.Delete(inSubfolder);
        var central = Path.Combine(_lyrics, "Dance", "Artist - Title.lrc");
        Directory.CreateDirectory(Path.GetDirectoryName(central)!);
        File.WriteAllText(central, "central");
        foreach (var mode in Enum.GetValues<LyricsLocationMode>())
        {
            LyricsSidecarLocator.Mode = mode;
            Assert.Equal(central, LyricsSidecarLocator.ForWrite(_audio, ".lrc"));
        }
    }

    [Fact]
    public void RenamedPaths_PairUpPlaceByPlace()
    {
        Use(LyricsLocationMode.CentralMirrored);
        var moved = Path.Combine(_hiphop, "Artist - Title.mp3");

        var pairs = LyricsSidecarLocator.RenamedPaths(_audio, moved, ".lrc").ToList();

        Assert.Contains((Path.ChangeExtension(_audio, ".lrc"), Path.ChangeExtension(moved, ".lrc")), pairs);
        Assert.Contains((Path.Combine(_dance, "lyrics", "Artist - Title.lrc"), Path.Combine(_hiphop, "lyrics", "Artist - Title.lrc")), pairs);
        Assert.Contains((Path.Combine(_lyrics, "Dance", "Artist - Title.lrc"), Path.Combine(_lyrics, "Hip Hop en Rap", "Artist - Title.lrc")), pairs);
        Assert.Equal(3, pairs.Count);
    }

    [Fact]
    public void MoveIfPresent_FollowsARenamedSong_AndRemovesTheLyricsFolderItEmptied()
    {
        LyricsSidecarLocator.Mode = LyricsLocationMode.Subfolder;
        var old = Path.Combine(_dance, "lyrics", "Artist - Title.lrc");
        Directory.CreateDirectory(Path.GetDirectoryName(old)!);
        File.WriteAllText(old, "x");
        var moved = Path.Combine(_hiphop, "Artist - Title.mp3");

        foreach (var (from, to) in LyricsSidecarLocator.RenamedPaths(_audio, moved, ".lrc"))
            LyricsSidecarLocator.MoveIfPresent(from, to);

        Assert.Equal("x", File.ReadAllText(Path.Combine(_hiphop, "lyrics", "Artist - Title.lrc")));
        Assert.False(Directory.Exists(Path.Combine(_dance, "lyrics")));
        Assert.True(File.Exists(_audio)); // the song's own folder is never touched
    }

    [Fact]
    public void RemoveIfEmptied_OnlyTakesEmptyLyricsFolders()
    {
        Use(LyricsLocationMode.CentralMirrored);
        var deep = Path.Combine(_lyrics, "Dance", "Sub");
        Directory.CreateDirectory(deep);
        File.WriteAllText(Path.Combine(_lyrics, "keep.txt"), "x");

        LyricsSidecarLocator.RemoveIfEmptied(deep);
        Assert.False(Directory.Exists(Path.Combine(_lyrics, "Dance"))); // walked up through the empty parent
        Assert.True(Directory.Exists(_lyrics));                          // never the central folder itself

        // A music folder is not a lyrics folder, empty or not.
        var emptyAlbum = Path.Combine(_library, "Empty");
        Directory.CreateDirectory(emptyAlbum);
        LyricsSidecarLocator.RemoveIfEmptied(emptyAlbum);
        Assert.True(Directory.Exists(emptyAlbum));

        // A lyrics subfolder that still holds something stays.
        var sub = Path.Combine(_dance, "lyrics");
        Directory.CreateDirectory(sub);
        File.WriteAllText(Path.Combine(sub, "other.lrc"), "x");
        LyricsSidecarLocator.RemoveIfEmptied(sub);
        Assert.True(Directory.Exists(sub));
    }

    [Fact]
    public void Writer_Subfolder_SavesIntoItAndLeavesTheGenreFolderClean()
    {
        LyricsSidecarLocator.Mode = LyricsLocationMode.Subfolder;
        var registry = new AppWrittenSidecarRegistry(Path.Combine(_root, "registry.json"));
        var writer = new LyricsWriter(new LyricsWriterTests.StubMetadata(), null, registry, Path.Combine(_root, "cache"));
        var track = new Track { Title = "Title", FilePath = _audio, SourceType = SourceType.Local };

        var outcome = writer.SaveDetailed(track, null, "[00:01.00]Hello", embedInTags: false, replaceForeignSidecar: false);

        Assert.True(outcome.SidecarWritten);
        Assert.True(File.Exists(Path.Combine(_dance, "lyrics", "Artist - Title.lrc")));
        Assert.False(File.Exists(Path.ChangeExtension(_audio, ".lrc")));

        // Removing the lyrics takes the emptied subfolder with them.
        writer.Remove(track, clearTags: false);
        Assert.False(Directory.Exists(Path.Combine(_dance, "lyrics")));
    }

    [Fact]
    public void Move_Mirrored_SortsLyricsByGenre_AndSkipsNameClashes()
    {
        Use(LyricsLocationMode.CentralMirrored);
        var hiphopAudio = Path.Combine(_hiphop, "A - B.mp3");
        File.WriteAllText(hiphopAudio, "x");
        File.WriteAllText(Path.ChangeExtension(_audio, ".lrc"), "lrc");
        File.WriteAllText(Path.ChangeExtension(_audio, ".elrc"), "elrc");
        File.WriteAllText(Path.ChangeExtension(_audio, ".txt"), "notes");
        File.WriteAllText(Path.ChangeExtension(hiphopAudio, ".lrc"), "hh");
        Directory.CreateDirectory(Path.Combine(_lyrics, "Dance"));
        File.WriteAllText(Path.Combine(_lyrics, "Dance", "Artist - Title.elrc"), "taken");
        var registry = new AppWrittenSidecarRegistry(Path.Combine(_root, "registry.json"));
        registry.Add(Path.ChangeExtension(_audio, ".lrc"));

        var (moved, skipped) = SettingsViewModel.MoveLyricsFilesToLocation(new[] { _audio, hiphopAudio }, registry);

        Assert.Equal(2, moved);
        Assert.Equal(1, skipped);
        Assert.Equal("lrc", File.ReadAllText(Path.Combine(_lyrics, "Dance", "Artist - Title.lrc")));
        Assert.Equal("hh", File.ReadAllText(Path.Combine(_lyrics, "Hip Hop en Rap", "A - B.lrc")));
        Assert.Equal("taken", File.ReadAllText(Path.Combine(_lyrics, "Dance", "Artist - Title.elrc")));
        Assert.True(File.Exists(Path.ChangeExtension(_audio, ".elrc")));
        // A .txt beside a song may be the user's notes: it stays.
        Assert.True(File.Exists(Path.ChangeExtension(_audio, ".txt")));
        // The app's own file is still known as its own at the new place.
        Assert.True(registry.Contains(Path.Combine(_lyrics, "Dance", "Artist - Title.lrc")));
        Assert.False(registry.Contains(Path.ChangeExtension(_audio, ".lrc")));
    }

    /// <summary>Back to Beside: the same button brings the files back, the .txt saved into the
    /// lyrics folder included, and the emptied lyrics folders go.</summary>
    [Fact]
    public void Move_BackToBeside_BringsEverythingBack_AndRemovesTheEmptiedFolders()
    {
        Use(LyricsLocationMode.Beside);
        var sub = Path.Combine(_dance, "lyrics");
        Directory.CreateDirectory(sub);
        File.WriteAllText(Path.Combine(sub, "Artist - Title.lrc"), "lrc");
        File.WriteAllText(Path.Combine(sub, "Artist - Title.txt"), "plain");
        var central = Path.Combine(_lyrics, "Dance");
        Directory.CreateDirectory(central);
        File.WriteAllText(Path.Combine(central, "Artist - Title.ttml"), "ttml");
        File.WriteAllText(Path.Combine(central, "Artist - Title (Live).lrc"), "another song");
        var registry = new AppWrittenSidecarRegistry(Path.Combine(_root, "registry.json"));

        var (moved, skipped) = SettingsViewModel.MoveLyricsFilesToLocation(new[] { _audio }, registry);

        Assert.Equal(3, moved);
        Assert.Equal(0, skipped);
        Assert.Equal("lrc", File.ReadAllText(Path.ChangeExtension(_audio, ".lrc")));
        Assert.Equal("plain", File.ReadAllText(Path.ChangeExtension(_audio, ".txt")));
        Assert.Equal("ttml", File.ReadAllText(Path.ChangeExtension(_audio, ".ttml")));
        Assert.False(Directory.Exists(sub));
        // Another song's file is not this song's: it stays, and so does its folder.
        Assert.True(File.Exists(Path.Combine(central, "Artist - Title (Live).lrc")));

        // Run again: nothing left to do.
        Assert.Equal((0, 0), SettingsViewModel.MoveLyricsFilesToLocation(new[] { _audio }, registry));
    }

    private sealed class NoOpPlayHistory : IPlayHistoryService
    {
        public IReadOnlyList<PlayHistoryEvent> Events => Array.Empty<PlayHistoryEvent>();
        public Task PreloadAsync() => Task.CompletedTask;
        public void RecordPlay(Track track) { }
        public void RecordSkip(Track track) { }
        public Task FlushAsync() => Task.CompletedTask;
    }

    [Avalonia.Headless.XUnit.AvaloniaFact]
    public async Task Settings_OffersThreePlaces_RefusesABadSubfolderName_AndSavesTheChoice()
    {
        var persistence = new PersistenceService(Path.Combine(_root, "profile"));
        var vm = new SettingsViewModel(persistence, new FakeLibraryService(), new NoOpPlayHistory());
        await vm.LoadAsync();
        try
        {
            Assert.Equal(new[] { "Beside", "Subfolder", "CentralMirrored" }, vm.LyricsLocationOptions.Select(o => o.Value));
            Assert.Equal("Beside", vm.SelectedLyricsLocationOption?.Value);
            Assert.True(vm.MoveLyricsFilesCommand.CanExecute(null)); // Beside: brings files back

            vm.SelectedLyricsLocationOption = vm.LyricsLocationOptions.Single(o => o.Value == "Subfolder");
            Assert.True(vm.IsLyricsLocationSubfolder);
            Assert.Equal(LyricsLocationMode.Subfolder, LyricsSidecarLocator.Mode);

            vm.LyricsSubfolderName = "  words ";
            Assert.Equal("words", vm.LyricsSubfolderName);
            Assert.Equal("words", LyricsSidecarLocator.SubfolderName);
            foreach (var bad in new[] { "a/b", "..", "", "CON" })
            {
                vm.LyricsSubfolderName = bad;
                Assert.Equal("words", vm.LyricsSubfolderName); // the box goes back to the name in use
            }

            // One folder, none picked yet: nothing to gather into, and lyrics stay beside the songs.
            vm.SelectedLyricsLocationOption = vm.LyricsLocationOptions.Single(o => o.Value == "CentralMirrored");
            Assert.True(vm.ShowLyricsFolderNeededHint);
            Assert.False(vm.MoveLyricsFilesCommand.CanExecute(null));
            Assert.Equal(Path.ChangeExtension(_audio, ".lrc"), LyricsSidecarLocator.PathFor(_audio, ".lrc"));
            vm.PickLyricsFolder = () => Task.FromResult<string?>(_lyrics);
            await vm.BrowseLyricsFolderCommand.ExecuteAsync(null);
            Assert.Equal(_lyrics, vm.LyricsFolder);
            Assert.True(vm.MoveLyricsFilesCommand.CanExecute(null));

            await vm.SaveAsync();
            var saved = await persistence.LoadSettingsAsync();
            Assert.Equal("CentralMirrored", saved.LyricsLocationMode);
            Assert.Equal("words", saved.LyricsSubfolderName);
            Assert.Equal(_lyrics, saved.LyricsFolder);
            Assert.Equal("Beside", new AppSettings().LyricsLocationMode);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        }
    }
}

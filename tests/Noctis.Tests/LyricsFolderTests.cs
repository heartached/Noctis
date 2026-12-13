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
    public void Beside_UsesTheSongsFolder()
    {
        Assert.Equal(Path.ChangeExtension(_audio, ".lrc"), LyricsSidecarLocator.PathFor(_audio, ".lrc"));
        Assert.Equal(new[] { _dance }, LyricsSidecarLocator.SearchDirectories(_audio));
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

    [Fact]
    public void Subfolder_NameThatIsAPathFallsBackToDefault()
    {
        LyricsSidecarLocator.Mode = LyricsLocationMode.Subfolder;
        LyricsSidecarLocator.SubfolderName = "a/b";

        Assert.Equal(Path.Combine(_dance, "lyrics"), LyricsSidecarLocator.WriteDirectory(_audio));
    }

    [Fact]
    public void CentralFlat_PutsEverythingInOneFolder()
    {
        Use(LyricsLocationMode.CentralFlat);

        Assert.Equal(Path.Combine(_lyrics, "Artist - Title.lrc"), LyricsSidecarLocator.PathFor(_audio, ".lrc"));
        Assert.Equal(Path.Combine(_lyrics, "A - B.lrc"), LyricsSidecarLocator.PathFor(Path.Combine(_hiphop, "A - B.mp3"), ".lrc"));
    }

    [Fact]
    public void CentralMirrored_KeepsEachGenreApart()
    {
        Use(LyricsLocationMode.CentralMirrored);

        Assert.Equal(Path.Combine(_lyrics, "Dance", "Artist - Title.lrc"), LyricsSidecarLocator.PathFor(_audio, ".lrc"));
        Assert.Equal(Path.Combine(_lyrics, "Hip Hop en Rap", "A - B.lrc"), LyricsSidecarLocator.PathFor(Path.Combine(_hiphop, "A - B.mp3"), ".lrc"));
    }

    [Fact]
    public void CentralMirrored_SongOutsideEveryMusicFolder_GoesFlat()
    {
        Use(LyricsLocationMode.CentralMirrored);
        var elsewhere = Path.Combine(_root, "other", "X - Y.mp3");

        Assert.Equal(Path.Combine(_lyrics, "X - Y.lrc"), LyricsSidecarLocator.PathFor(elsewhere, ".lrc"));
    }

    [Fact]
    public void CentralMode_WithoutAFolder_StaysBesideTheSong()
    {
        LyricsSidecarLocator.Mode = LyricsLocationMode.CentralFlat;

        Assert.Equal(Path.ChangeExtension(_audio, ".lrc"), LyricsSidecarLocator.PathFor(_audio, ".lrc"));
    }

    [Fact]
    public void ForWrite_KeepsAnExistingFileWhereItIs()
    {
        Use(LyricsLocationMode.CentralMirrored);
        var beside = Path.ChangeExtension(_audio, ".lrc");
        File.WriteAllText(beside, "old");

        Assert.Equal(beside, LyricsSidecarLocator.ForWrite(_audio, ".lrc"));
    }

    [Fact]
    public void RenamedPaths_FollowTheConfiguredLocationToo()
    {
        Use(LyricsLocationMode.CentralMirrored);
        var moved = Path.Combine(_hiphop, "Artist - Title.mp3");

        var pairs = LyricsSidecarLocator.RenamedPaths(_audio, moved, ".lrc").ToList();

        Assert.Contains((Path.ChangeExtension(_audio, ".lrc"), Path.ChangeExtension(moved, ".lrc")), pairs);
        Assert.Contains((Path.Combine(_lyrics, "Dance", "Artist - Title.lrc"), Path.Combine(_lyrics, "Hip Hop en Rap", "Artist - Title.lrc")), pairs);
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

        var (moved, skipped) = SettingsViewModel.MoveLyricsFilesToLocation(new[] { _audio, hiphopAudio }, registry);

        Assert.Equal(2, moved);
        Assert.Equal(1, skipped);
        Assert.Equal("lrc", File.ReadAllText(Path.Combine(_lyrics, "Dance", "Artist - Title.lrc")));
        Assert.Equal("hh", File.ReadAllText(Path.Combine(_lyrics, "Hip Hop en Rap", "A - B.lrc")));
        Assert.Equal("taken", File.ReadAllText(Path.Combine(_lyrics, "Dance", "Artist - Title.elrc")));
        Assert.True(File.Exists(Path.ChangeExtension(_audio, ".elrc")));
        Assert.True(File.Exists(Path.ChangeExtension(_audio, ".txt")));
    }
}

using Noctis.Helpers;
using Noctis.Models;
using Noctis.Services;
using Noctis.Services.Lyrics;
using Noctis.ViewModels;
using Xunit;

namespace Noctis.Tests;

[CollectionDefinition(nameof(LyricsFolderTests), DisableParallelization = true)]
public sealed class LyricsFolderCollection { }

/// <summary>The lyrics folder setting: the locator, the writer's target and the move of existing files.</summary>
[Collection(nameof(LyricsFolderTests))]
public class LyricsFolderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "noctis-lf-" + Guid.NewGuid().ToString("N"));
    private readonly string _music;
    private readonly string _lyrics;
    private readonly string _audio;

    public LyricsFolderTests()
    {
        _music = Path.Combine(_root, "music", "deathcore");
        _lyrics = Path.Combine(_root, "lyrics");
        Directory.CreateDirectory(_music);
        _audio = Path.Combine(_music, "Artist - Title.mp3");
        File.WriteAllText(_audio, "x");
    }

    public void Dispose()
    {
        LyricsSidecarLocator.Folder = string.Empty;
        try { Directory.Delete(_root, recursive: true); } catch { /* temp */ }
    }

    [Fact]
    public void Locator_WithoutFolder_UsesBesideTheSong()
    {
        LyricsSidecarLocator.Folder = string.Empty;

        Assert.Equal(Path.ChangeExtension(_audio, ".lrc"), LyricsSidecarLocator.PathFor(_audio, ".lrc"));
        Assert.Equal(new[] { _music }, LyricsSidecarLocator.SearchDirectories(_audio));
    }

    [Fact]
    public void Locator_WithFolder_WritesThereAndStillReadsBeside()
    {
        LyricsSidecarLocator.Folder = _lyrics;

        Assert.Equal(Path.Combine(_lyrics, "Artist - Title.lrc"), LyricsSidecarLocator.PathFor(_audio, ".lrc"));
        Assert.Equal(new[] { _lyrics, _music }, LyricsSidecarLocator.SearchDirectories(_audio));
    }

    [Fact]
    public void ForWrite_KeepsAnExistingFileWhereItIs()
    {
        LyricsSidecarLocator.Folder = _lyrics;
        var beside = Path.ChangeExtension(_audio, ".lrc");
        File.WriteAllText(beside, "old");

        Assert.Equal(beside, LyricsSidecarLocator.ForWrite(_audio, ".lrc"));
    }

    [Fact]
    public void Writer_WithFolder_SavesIntoItAndLeavesTheMusicFolderClean()
    {
        LyricsSidecarLocator.Folder = _lyrics;
        var registry = new AppWrittenSidecarRegistry(Path.Combine(_root, "registry.json"));
        var writer = new LyricsWriter(new LyricsWriterTests.StubMetadata(), null, registry, Path.Combine(_root, "cache"));
        var track = new Track { Title = "Title", FilePath = _audio, SourceType = SourceType.Local };

        var outcome = writer.SaveDetailed(track, null, "[00:01.00]Hello", embedInTags: false, replaceForeignSidecar: false);

        Assert.True(outcome.SidecarWritten);
        Assert.True(File.Exists(Path.Combine(_lyrics, "Artist - Title.lrc")));
        Assert.False(File.Exists(Path.ChangeExtension(_audio, ".lrc")));
    }

    [Fact]
    public void Move_TakesLyricsFilesOutOfTheMusicFolder_AndSkipsNameClashes()
    {
        File.WriteAllText(Path.ChangeExtension(_audio, ".lrc"), "lrc");
        File.WriteAllText(Path.ChangeExtension(_audio, ".elrc"), "elrc");
        File.WriteAllText(Path.ChangeExtension(_audio, ".txt"), "notes");
        Directory.CreateDirectory(_lyrics);
        File.WriteAllText(Path.Combine(_lyrics, "Artist - Title.elrc"), "taken");
        var registry = new AppWrittenSidecarRegistry(Path.Combine(_root, "registry.json"));

        var (moved, skipped) = SettingsViewModel.MoveLyricsFilesInto(_lyrics, new[] { _audio }, registry);

        Assert.Equal(1, moved);
        Assert.Equal(1, skipped);
        Assert.Equal("lrc", File.ReadAllText(Path.Combine(_lyrics, "Artist - Title.lrc")));
        Assert.Equal("taken", File.ReadAllText(Path.Combine(_lyrics, "Artist - Title.elrc")));
        Assert.True(File.Exists(Path.ChangeExtension(_audio, ".elrc")));
        Assert.True(File.Exists(Path.ChangeExtension(_audio, ".txt")));
    }
}

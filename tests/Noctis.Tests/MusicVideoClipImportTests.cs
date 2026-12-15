using System.Diagnostics;
using Noctis.Models;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-01: a music video clip next to its song (Song.mp4 beside Song.flac, the lyrics page's
/// documented sidecar, since 09-15) was also imported as a song of its own: .mp4 has been an
/// importable audio extension since the first commit, so every user of the feature got a second
/// "song" with the song's title. A clip the lyrics page would play for a song is not imported,
/// on a scan, by the folder watcher, or by a drop / Add Files; an entry already in the library
/// drops out on the next scan without touching the real song; a stand-alone .mp4 still imports.
/// </summary>
[Collection("MetadataServiceStatics")]
public class MusicVideoClipImportTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "NoctisTests", "mvclip-" + Guid.NewGuid().ToString("N"));
    private readonly string _music;

    public MusicVideoClipImportTests()
    {
        _music = Path.Combine(_root, "music", "Album");
        Directory.CreateDirectory(_music);
    }

    public void Dispose() { try { Directory.Delete(_root, recursive: true); } catch { } }

    private sealed class NoOpAudit : IAuditTrailService
    {
        public Task AppendAsync(AuditEvent auditEvent, CancellationToken ct = default) => Task.CompletedTask;
    }

    private LibraryService NewLibrary(string? dataDir = null)
    {
        var persistence = new PersistenceService(dataDir ?? Path.Combine(_root, "data"));
        return new LibraryService(new MetadataService(), persistence, new SqliteLibraryIndexService(persistence), new NoOpAudit(),
            fileSystem: new LocalFileSystemSource());
    }

    private static string? Ffmpeg() => new AudioConverterService(() => string.Empty, new MetadataService()).GetFfmpegPath();

    /// <summary>A real audio file and a real video-only .mp4 (TagLib reads both, as in the field).</summary>
    private static void Make(string ffmpeg, string path, bool video)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var args = video
            ? $"-v error -y -f lavfi -i testsrc=size=160x90:rate=10 -t 3 -an -c:v libx264 -pix_fmt yuv420p \"{path}\""
            : $"-v error -y -f lavfi -i sine=frequency=440:duration=3 -metadata title=\"{Path.GetFileNameWithoutExtension(path)}\" \"{path}\"";
        using var p = Process.Start(new ProcessStartInfo(ffmpeg, args) { UseShellExecute = false, CreateNoWindow = true })!;
        p.WaitForExit(60_000);
        Assert.True(File.Exists(path), path);
    }

    [Fact]
    public void WhatCountsAsASongsClip()
    {
        File.WriteAllText(Path.Combine(_music, "Song.flac"), "a");
        foreach (var name in new[] { "Song.mp4", "Song.MKV", "Song.webm", "Song.mov", "Song.m4v" })
            File.WriteAllText(Path.Combine(_music, name), "v");
        Directory.CreateDirectory(Path.Combine(_music, "Videos"));
        File.WriteAllText(Path.Combine(_music, "Videos", "song.mp4"), "v");
        File.WriteAllText(Path.Combine(_music, "Lone.mp4"), "v");
        File.WriteAllText(Path.Combine(_music, "Pair.mp4"), "v");
        File.WriteAllText(Path.Combine(_music, "Pair.webm"), "v"); // two videos, no audio: neither is a song's clip

        foreach (var name in new[] { "Song.mp4", "Song.MKV", "Song.webm", "Song.mov", "Song.m4v", Path.Combine("Videos", "song.mp4") })
            Assert.True(MusicVideoClips.IsSongClip(Path.Combine(_music, name)), name);
        Assert.False(MusicVideoClips.IsSongClip(Path.Combine(_music, "Lone.mp4")));
        Assert.False(MusicVideoClips.IsSongClip(Path.Combine(_music, "Pair.mp4")));
        Assert.False(MusicVideoClips.IsSongClip(Path.Combine(_music, "Song.flac")));

        // The folder watcher's filter.
        Assert.False(LibraryWatcherService.IsAudio(Path.Combine(_music, "Song.mp4")));
        Assert.True(LibraryWatcherService.IsAudio(Path.Combine(_music, "Lone.mp4")));
        Assert.True(LibraryWatcherService.IsAudio(Path.Combine(_music, "Song.flac")));
    }

    [Fact]
    public async Task Scan_LeavesTheClipOut_KeepsAStandAloneMp4_AndDropsAnOldClipEntry_KeepingTheSong()
    {
        var ffmpeg = Ffmpeg();
        Assert.SkipWhen(ffmpeg == null, "no ffmpeg on this machine");
        Make(ffmpeg!, Path.Combine(_music, "Song.flac"), video: false);
        Make(ffmpeg!, Path.Combine(_music, "Lone.mp4"), video: true);
        Make(ffmpeg!, Path.Combine(_music, "Later.mp4"), video: true); // no song of its name yet

        var library = NewLibrary();
        var roots = new[] { Path.Combine(_root, "music") };
        await library.ScanAsync(roots, TestContext.Current.CancellationToken);
        Assert.Equal(new[] { "Later.mp4", "Lone.mp4", "Song.flac" }, Files(library));
        var song = library.Tracks.Single(t => t.FilePath.EndsWith("Song.flac"));
        song.PlayCount = 9;
        song.IsFavorite = true;

        // An old library: Later.mp4 came in as a song; now its song arrives beside it.
        Make(ffmpeg!, Path.Combine(_music, "Later.flac"), video: false);
        Make(ffmpeg!, Path.Combine(_music, "Song.mp4"), video: true);
        await library.ScanAsync(roots, TestContext.Current.CancellationToken);

        Assert.Equal(new[] { "Later.flac", "Lone.mp4", "Song.flac" }, Files(library));
        var kept = library.Tracks.Single(t => t.FilePath.EndsWith("Song.flac"));
        Assert.Equal(song.Id, kept.Id);
        Assert.Equal(9, kept.PlayCount);
        Assert.True(kept.IsFavorite);
    }

    /// <summary>12-12: an album's animated cover beside its music (cover.mp4, the documented
    /// place for a user's own loop) came in as a silent extra song in an album of its own.</summary>
    [Fact]
    public async Task Scan_LeavesTheAlbumsAnimatedCoverOut_AndDropsAnOldEntryForIt()
    {
        var ffmpeg = Ffmpeg();
        Assert.SkipWhen(ffmpeg == null, "no ffmpeg on this machine");
        var loopOnly = Path.Combine(_root, "music", "Loops");
        Make(ffmpeg!, Path.Combine(loopOnly, "cover.mp4"), video: true);   // no song beside it: still a file to import
        Make(ffmpeg!, Path.Combine(_music, "cover.mp4"), video: true);     // an old library: imported before its song came

        var library = NewLibrary();
        var roots = new[] { Path.Combine(_root, "music") };
        await library.ScanAsync(roots, TestContext.Current.CancellationToken);
        Assert.Equal(2, library.Tracks.Count);

        Make(ffmpeg!, Path.Combine(_music, "Song.flac"), video: false);
        await library.ScanAsync(roots, TestContext.Current.CancellationToken);

        Assert.Equal(new[] { Path.Combine("Album", "Song.flac"), Path.Combine("Loops", "cover.mp4") },
            library.Tracks.Select(t => Path.GetRelativePath(Path.Combine(_root, "music"), t.FilePath)).OrderBy(n => n, StringComparer.Ordinal));
        Assert.True(AnimatedCoverLocator.IsAlbumLoop(Path.Combine(_music, "COVER.MP4")));
        Assert.False(AnimatedCoverLocator.IsAlbumLoop(Path.Combine(loopOnly, "cover.mp4")));
        Assert.False(AnimatedCoverLocator.IsAlbumLoop(Path.Combine(_music, "Song.flac")));
        Assert.False(LibraryWatcherService.IsAudio(Path.Combine(_music, "cover.mp4")));

        // Dropped or added by hand with its songs: the songs only.
        var other = NewLibrary(Path.Combine(_root, "data2"));
        await other.ImportFilesAsync(Directory.GetFiles(_music), TestContext.Current.CancellationToken);
        Assert.Equal(new[] { "Song.flac" }, Files(other));
    }

    [Fact]
    public async Task DropOrAddFiles_ImportsTheSongButNotItsClip()
    {
        var ffmpeg = Ffmpeg();
        Assert.SkipWhen(ffmpeg == null, "no ffmpeg on this machine");
        var outside = Path.Combine(_root, "elsewhere");
        Make(ffmpeg!, Path.Combine(outside, "Dropped.flac"), video: false);
        Make(ffmpeg!, Path.Combine(outside, "Dropped.mp4"), video: true);
        Make(ffmpeg!, Path.Combine(outside, "Alone.mp4"), video: true);

        var library = NewLibrary();
        await library.ImportFilesAsync(Directory.GetFiles(outside), TestContext.Current.CancellationToken);
        Assert.Equal(new[] { "Alone.mp4", "Dropped.flac" }, Files(library));
    }

    private static string[] Files(LibraryService library) =>
        library.Tracks.Select(t => Path.GetFileName(t.FilePath)).OrderBy(n => n, StringComparer.Ordinal).ToArray();
}

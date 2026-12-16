using Avalonia.Headless.XUnit;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Lead 12-16: with Skip songs you already have on, a duplicate dropped onto a playlist (or
/// dropped to make a new one) stays out of the library, and the copy it stayed out for joins the
/// playlist in its place, in drop order, never twice. Both import modes.
/// </summary>
[Collection("MetadataServiceStatics")]
public class SkipKnownSongsDropTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "NoctisTests", "skipdrop-" + Guid.NewGuid().ToString("N"));
    private string Music => Path.Combine(_root, "music");
    private string Downloads => Path.Combine(_root, "Downloads", "Mix");
    private string Kept => Path.Combine(Music, "Album", "01.mp3");
    private string Copy => Path.Combine(Downloads, "hello copy.mp3");
    private string Fresh => Path.Combine(Downloads, "world.mp3");

    public SkipKnownSongsDropTests()
    {
        WriteMp3(Kept, "Hello");
        WriteMp3(Copy, "Hello");
        WriteMp3(Fresh, "World");
    }

    public void Dispose() { try { Directory.Delete(_root, recursive: true); } catch { } }

    private static void WriteMp3(string path, string title)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var frame = new byte[417];
        frame[0] = 0xFF; frame[1] = 0xFB; frame[2] = 0x90; frame[3] = 0x00;
        using (var fs = File.Create(path))
            for (int i = 0; i < 80; i++) fs.Write(frame, 0, frame.Length);
        using var f = TagLib.File.Create(path);
        f.Tag.Title = title; f.Tag.Performers = new[] { "Tester" }; f.Tag.Album = "Fixture Album";
        TestTagFiles.Save(f);
    }

    private sealed record Setup(LibraryService Library, SidebarViewModel Sidebar, DroppedFilesService Drops);

    private async Task<Setup> SetUpAsync()
    {
        var persistence = new PersistenceService(Path.Combine(_root, "data"));
        await persistence.SaveSettingsAsync(new AppSettings { MusicFolders = { Music }, SkipKnownSongs = true });
        var library = new LibraryService(new MetadataService(), persistence,
            new SqliteLibraryIndexService(persistence), new NullAudit());
        await library.ScanAsync(new[] { Music });
        var sidebar = new SidebarViewModel(persistence, library);
        await sidebar.LoadPlaylistsAsync();
        return new Setup(library, sidebar, new DroppedFilesService(library, sidebar));
    }

    private static string[] Paths(Setup s, Playlist p) => p.TrackIds.Select(id => s.Library.GetTrackById(id)!.FilePath).ToArray();

    [AvaloniaFact]
    public async Task InPlace_OntoAPlaylist_TheKeptCopyJoins_InDropOrder_NeverTwice()
    {
        var s = await SetUpAsync();
        var mine = await s.Sidebar.CreatePlaylistFromTracksAsync("Mine", Array.Empty<Track>());

        var result = await s.Drops.AddToPlaylistAsync(mine.Id, new[] { Fresh, Copy });

        Assert.Equal(1, result.Skipped);
        Assert.Equal(2, result.Added);
        Assert.Equal(new[] { Fresh, Kept }, Paths(s, mine), StringComparer.OrdinalIgnoreCase);
        Assert.Null(s.Library.GetTrackById(LibraryService.TrackIdForPath(Copy)));

        var again = await s.Drops.AddToPlaylistAsync(mine.Id, new[] { Copy });
        Assert.Equal(0, again.Added);
        Assert.Equal(1, again.Skipped);
        Assert.Equal(2, mine.TrackIds.Count);
    }

    [AvaloniaFact]
    public async Task InPlace_NewPlaylist_HoldsTheKeptCopy_InDropOrder()
    {
        var s = await SetUpAsync();

        var result = await s.Drops.CreatePlaylistAsync(new[] { Copy, Fresh }, "New Playlist");

        Assert.Equal(1, result.Skipped);
        Assert.Equal(new[] { Kept, Fresh }, Paths(s, result.Playlist!), StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>"Import dropped files" on: the check before the move names the copy kept for each
    /// skipped file, and the drop's file map points the skipped file at it (at its moved place
    /// when that copy came in with the same drop).</summary>
    [AvaloniaFact]
    public async Task Managed_TheSkippedFileMapsToTheKeptCopy()
    {
        var s = await SetUpAsync();

        var skipped = await s.Library.FindSongsYouHaveAsync(new[] { Copy, Fresh });

        Assert.Equal(Kept, Assert.Single(skipped).Value, ignoreCase: true);
        Assert.Equal(Copy, skipped.Single().Key, ignoreCase: true);

        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [Fresh] = @"C:\Imports\world.mp3",
            [@"C:\Down\b.mp3"] = @"C:\Imports\b.mp3",
        };
        MainWindowViewModel.MapSkippedToKeptCopies(map, new Dictionary<string, string>
        {
            [Copy] = Kept,
            [@"C:\Down\a.mp3"] = @"C:\Down\b.mp3",
        });
        Assert.Equal(Kept, map[Copy]);
        Assert.Equal(@"C:\Imports\b.mp3", map[@"C:\Down\a.mp3"]);
    }

    private sealed class NullAudit : IAuditTrailService
    {
        public Task AppendAsync(AuditEvent auditEvent, CancellationToken ct = default) => Task.CompletedTask;
    }
}

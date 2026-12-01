using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Noctis.Controls;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// GitHub #270: memory climbed with every song change while the lyrics page was open. The
/// now-playing surfaces (the lyrics page's cover, the player's cover behind the blurred
/// backdrop and the fallbacks) each decode the new song's cover, and when the song moved on
/// the old decode stayed in the shared cache as an ordinary entry until the 128 MB byte
/// budget pushed it out: measured live (11-30, 64 song changes, 3000 px covers) the cache
/// grew from 22 to 128 MB of covers of songs already played, one exact-size cover (1.3 MB
/// at a 586 px slot, 3.5 MB at 945 px on a 4K screen) plus a 1 MB player cover per song.
/// A song's cover on these surfaces is shown once; when the next song replaces it, it goes.
/// </summary>
[Collection("ArtworkCache")]
public class NowPlayingCoverRetentionTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("noctis-np-covers").FullName;
    private readonly ITestOutputHelper _output;

    public NowPlayingCoverRetentionTests(ITestOutputHelper output)
    {
        _output = output;
        ArtworkCache.DisposeGrace = TimeSpan.Zero;
        ArtworkCache.ClearForTests();
        ArtworkCache.DecoderOverride = (_, width) =>
            new WriteableBitmap(new PixelSize(width, width), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
    }

    public void Dispose()
    {
        ArtworkCache.ClearForTests();
        ArtworkCache.DecoderOverride = null;
        ArtworkCache.DisposeGrace = TimeSpan.FromSeconds(2);
        ArtworkCache.MaxCacheBytes = 128L * 1024 * 1024;
        try { Directory.Delete(_dir, true); } catch { }
    }

    private string Cover(int i)
    {
        var path = Path.Combine(_dir, $"cover{i}.jpg");
        if (!File.Exists(path)) File.WriteAllBytes(path, new byte[16]);
        return path;
    }

    private static async Task PumpUntil(Func<bool> condition, int budgetMs = 60000)
    {
        var deadline = Environment.TickCount64 + budgetMs;
        while (!condition() && Environment.TickCount64 < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            await Task.Delay(10);
        }
        Dispatcher.UIThread.RunJobs();
    }

    private static CachedImage ShownCover(MediaArtwork art) =>
        art.GetVisualDescendants().OfType<CachedImage>().First(c => c.IsEffectivelyVisible);

    [AvaloniaFact]
    public async Task LyricsPageCover_DropsThePreviousSongsDecode()
    {
        // The lyrics page's cover: MediaArtwork in a fixed slot (LyricsView sizes AlbumArtBorder).
        var art = new MediaArtwork { Width = 300, Height = 300 };
        var window = new Window { Width = 600, Height = 600, Content = art };
        window.Show();
        try
        {
            for (var i = 0; i < 8; i++)
            {
                var path = Cover(i);
                art.SourcePath = path;
                await PumpUntil(() => ShownCover(art).Source is Bitmap b && ArtworkCache.TryGet(path, b.PixelSize.Width, exact: true) == b);
                Assert.NotNull(ShownCover(art).Source);
            }

            // Only the song on screen keeps a decode; the seven before it are gone from memory.
            Assert.Equal(1, ArtworkCache.Count);
            Assert.Equal(1, ArtworkCache.LiveBitmapCount);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task LyricsPageCover_KeepsACoverAnotherSurfaceStillShows()
    {
        var art = new MediaArtwork { Width = 300, Height = 300 };
        var window = new Window { Width = 600, Height = 600, Content = art };
        window.Show();
        try
        {
            var first = Cover(0);
            art.SourcePath = first;
            await PumpUntil(() => ShownCover(art).Source is Bitmap);
            var shown = (Bitmap)ShownCover(art).Source!;
            ArtworkCache.Acquire(shown); // another surface holds the same decode

            art.SourcePath = Cover(1);
            await PumpUntil(() => ShownCover(art).Source is Bitmap b && !ReferenceEquals(b, shown));

            Assert.Same(shown, ArtworkCache.TryGet(first, shown.PixelSize.Width, exact: true));
            ArtworkCache.Release(shown);
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>The whole lyrics page (#270's scenario, headless): eight song changes with the
    /// page open. Every cover decode is counted; afterwards no width of any earlier song's cover
    /// is left in memory.</summary>
    [AvaloniaFact]
    public async Task LyricsPage_SongChanges_LeaveOnlyTheCurrentCoverInMemory()
    {
        var decoded = new List<(string Path, int Width)>();
        ArtworkCache.DecoderOverride = (path, width) =>
        {
            lock (decoded) decoded.Add((path, width));
            return new WriteableBitmap(new PixelSize(width, width), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        };
        var player = new PlayerViewModel(new FakeAudioPlayer(), new FakeLibraryService(), new TestPersistenceService(), new FakeAnimatedCoverService());
        var vm = new LyricsViewModel(player, new LongLyricsKit.StubLrcLib(), new LongLyricsKit.StubNetEase(), new LongLyricsKit.StubMetadata(),
            new TestPersistenceService(), new FakeLibraryService())
        {
            ShowLyricsSearchDialog = _ => Task.CompletedTask,
            ExtraLyricsSources = Array.Empty<Services.Lyrics.OnlineLyricsSource>(),
        };
        var view = new Noctis.Views.LyricsView { DataContext = vm };
        var window = new Window { Width = 1600, Height = 900, Content = view };
        window.Show();
        var load = typeof(PlayerViewModel).GetMethod("LoadAlbumArt", BindingFlags.Instance | BindingFlags.NonPublic)!;
        try
        {
            var paths = new List<string>();
            for (var i = 0; i < 8; i++)
            {
                var path = Cover(i);
                paths.Add(path);
                var track = new Track { Title = $"Song {i}", Artist = "A", Album = $"Album {i}", AlbumId = Guid.NewGuid(), AlbumArtworkPath = path, FilePath = Path.Combine(_dir, $"t{i}.mp3") };
                player.CurrentTrack = track;
                load.Invoke(player, [track]);
                var cover = view.GetVisualDescendants().OfType<MediaArtwork>().First();
                await PumpUntil(() => player.AlbumArt is { } a && ArtworkCache.TryGet(path, 512) == a
                                       && ShownCover(cover).Source is Bitmap b && ArtworkCache.TryGet(path, b.PixelSize.Width, exact: true) == b);
            }
            GC.Collect();
            GC.WaitForPendingFinalizers();
            Dispatcher.UIThread.RunJobs();

            foreach (var old in paths.Take(paths.Count - 1))
            {
                var left = ArtworkCache.TryGetAnyWidth(old, 512);
                string widths;
                lock (decoded) widths = string.Join(",", decoded.Where(d => d.Path == old).Select(d => d.Width));
                Assert.True(left is null, $"{Path.GetFileName(old)} still cached at {left?.PixelSize.Width} px; decoded at {widths}");
            }
            Assert.Equal(ArtworkCache.Count, ArtworkCache.LiveBitmapCount);
            // The current song's: the player's 512 px cover, the page's own size, the play bar's thumbnail.
            Assert.InRange(ArtworkCache.Count, 1, 3);
            // What one song change decodes from the file: the player's cover and the page's cover (the
            // play bar's thumbnail is shrunk from the player's decode), no more.
            lock (decoded)
                Assert.All(paths, p => Assert.InRange(decoded.Count(d => d.Path == p), 1, 2));
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>
    /// Most listening is an album in order: every song shares one cover file. A change to a song
    /// with the same cover must cost no decode and never blank or swap the cover on any surface
    /// (the player's cover, the page's cover, the play bar's thumbnail): the paths and the
    /// player's bitmap do not change, so nothing is released. Then two albums alternating
    /// (A, B, A): going back to A decodes A again, and the old cover stays up until the new one lands.
    /// </summary>
    [AvaloniaFact]
    public async Task LyricsPage_SongsOfOneAlbum_KeepTheirCover_NoDecodeNoBlank()
    {
        var decoded = new List<(string Path, int Width)>();
        ArtworkCache.DecoderOverride = (path, width) =>
        {
            lock (decoded) decoded.Add((path, width));
            return new WriteableBitmap(new PixelSize(width, width), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        };
        int Decodes(string path) { lock (decoded) return decoded.Count(d => d.Path == path); }
        var player = new PlayerViewModel(new FakeAudioPlayer(), new FakeLibraryService(), new TestPersistenceService(), new FakeAnimatedCoverService());
        var vm = new LyricsViewModel(player, new LongLyricsKit.StubLrcLib(), new LongLyricsKit.StubNetEase(), new LongLyricsKit.StubMetadata(),
            new TestPersistenceService(), new FakeLibraryService())
        {
            ShowLyricsSearchDialog = _ => Task.CompletedTask,
            ExtraLyricsSources = Array.Empty<Services.Lyrics.OnlineLyricsSource>(),
        };
        var view = new Noctis.Views.LyricsView { DataContext = vm };
        var window = new Window { Width = 1600, Height = 900, Content = view };
        window.Show();
        var load = typeof(PlayerViewModel).GetMethod("LoadAlbumArt", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var cover = view.GetVisualDescendants().OfType<MediaArtwork>().First();
        var blanks = new List<string>();
        player.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(PlayerViewModel.AlbumArt) && player.AlbumArt is null) blanks.Add("player");
        };
        var hooked = new HashSet<CachedImage>();
        void Hook()
        {
            foreach (var image in view.GetVisualDescendants().OfType<CachedImage>().Where(c => c.IsEffectivelyVisible))
                if (hooked.Add(image))
                    image.PropertyChanged += (_, e) =>
                    {
                        if (e.Property == Image.SourceProperty && e.NewValue is null && e.OldValue is not null) blanks.Add(image.SourcePath ?? "?");
                    };
        }
        CachedImage? Bar(string path) => view.GetVisualDescendants().OfType<Noctis.Views.PlaybackBarView>().First()
            .GetVisualDescendants().OfType<CachedImage>().FirstOrDefault(c => c.SourcePath == path && c.Source is Bitmap);
        async Task Play(int song, int coverIndex, Guid album)
        {
            var path = Cover(coverIndex);
            var track = new Track { Title = $"Song {song}", Artist = "A", Album = $"Album {coverIndex}", AlbumId = album, AlbumArtworkPath = path, FilePath = Path.Combine(_dir, $"s{song}.mp3") };
            player.CurrentTrack = track;
            load.Invoke(player, [track]);
            await PumpUntil(() => player.AlbumArt is { } a && ArtworkCache.TryGet(path, 512) == a
                                   && ShownCover(cover).Source is Bitmap b && ArtworkCache.TryGet(path, b.PixelSize.Width, exact: true) == b
                                   && Bar(path) != null);
            await PumpUntil(() => false, 100);
            Hook();
        }
        try
        {
            var album = Guid.NewGuid();
            await Play(0, 0, album);
            var first = Decodes(Cover(0));
            var shown = (player.AlbumArt, ShownCover(cover).Source, Bar(Cover(0))!.Source);
            for (var song = 1; song < 8; song++)
            {
                await Play(song, 0, album);
                Assert.Same(shown.AlbumArt, player.AlbumArt);
                Assert.Same(shown.Item2, ShownCover(cover).Source);
                Assert.Same(shown.Item3, Bar(Cover(0))!.Source);
            }
            Assert.Equal(first, Decodes(Cover(0)));
            Assert.Empty(blanks);
            _output.WriteLine($"one album, 8 songs: {first} file decodes for the first song, 0 for the 7 after it");

            // A, B, A
            var a = Cover(1);
            var b = Cover(2);
            var albumA = Guid.NewGuid();
            await Play(10, 1, albumA);
            var aFirst = Decodes(a);
            await Play(11, 2, Guid.NewGuid());
            await Play(12, 1, albumA);
            var aAgain = Decodes(a) - aFirst;
            Assert.Empty(blanks);
            Assert.InRange(aAgain, 1, 2);
            _output.WriteLine($"A, B, A: A decoded {aFirst} times at first, {aAgain} again on return; B {Decodes(b)}; " +
                              $"widths on return {string.Join(",", decoded.Where(d => d.Path == a).Skip(aFirst).Select(d => d.Width))}");
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>A song skipped before its cover's decode landed: the decode is never shown, so
    /// it is not kept either.</summary>
    [AvaloniaFact]
    public async Task LyricsPageCover_SkippedBeforeItsDecodeLanded_IsNotKept()
    {
        var skipped = Cover(0);
        using var gate = new ManualResetEventSlim(false);
        ArtworkCache.DecoderOverride = (path, width) =>
        {
            if (path == skipped) gate.Wait(TimeSpan.FromSeconds(30));
            return new WriteableBitmap(new PixelSize(width, width), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        };
        var art = new MediaArtwork { Width = 300, Height = 300 };
        var window = new Window { Width = 600, Height = 600, Content = art };
        window.Show();
        try
        {
            art.SourcePath = skipped;
            await PumpUntil(() => false, 300); // its decode is under way, held at the gate
            var next = Cover(1);
            art.SourcePath = next;
            await PumpUntil(() => ShownCover(art).Source is Bitmap b && ArtworkCache.TryGet(next, b.PixelSize.Width, exact: true) == b);
            gate.Set();
            await PumpUntil(() => false, 500);

            Assert.Null(ArtworkCache.TryGetAnyWidth(skipped, 300));
        }
        finally
        {
            gate.Set();
            window.Close();
        }
    }

    private static bool IsDisposed(Bitmap bitmap)
    {
        try
        {
            using var frame = ((WriteableBitmap)bitmap).Lock();
            return false;
        }
        catch (Exception ex) when (ex is ObjectDisposedException or NullReferenceException)
        {
            return true;
        }
    }

    /// <summary>The lyrics page's blurred backdrop (and its Drift-tuned copy) is made from the
    /// player's cover. When the song moved on and the cache disposed that cover, the copies went
    /// to the finalizer; now they are disposed with it.</summary>
    [AvaloniaFact]
    public void BlurredBackdropCopies_AreDisposedWithTheirCover()
    {
        var source = ArtworkCache.LoadAndCache(Cover(0), 512, exact: false, acquire: true)!;
        var converter = new Noctis.Converters.PreBlurredArtworkConverter();
        var blurred = (Bitmap)converter.Convert(source, typeof(Avalonia.Media.IImage), null, System.Globalization.CultureInfo.InvariantCulture)!;
        var tuned = (Bitmap)converter.Convert(new List<object?> { source, true, 60, 80 }, typeof(Avalonia.Media.IImage), null, System.Globalization.CultureInfo.InvariantCulture)!;
        Assert.False(IsDisposed(blurred));
        Assert.False(IsDisposed(tuned));

        // The next song replaces it: the cover leaves the cache and is disposed (no grace in tests).
        ArtworkCache.ReleaseAndForget(source);
        Dispatcher.UIThread.RunJobs();

        Assert.True(IsDisposed(blurred));
        Assert.True(IsDisposed(tuned));
    }

    [AvaloniaFact]
    public async Task PlayerCover_DropsThePreviousSongsDecode()
    {
        var player = new PlayerViewModel(new FakeAudioPlayer(), new FakeLibraryService(), new TestPersistenceService(), new FakeAnimatedCoverService());
        var load = typeof(PlayerViewModel).GetMethod("LoadAlbumArt", BindingFlags.Instance | BindingFlags.NonPublic)!;

        for (var i = 0; i < 8; i++)
        {
            var path = Cover(i);
            var track = new Track { Title = $"t{i}", AlbumId = Guid.NewGuid(), AlbumArtworkPath = path, FilePath = Path.Combine(_dir, $"t{i}.mp3") };
            load.Invoke(player, [track]);
            await PumpUntil(() => player.AlbumArt is { } b && ArtworkCache.TryGet(path, 512) == b);
        }

        Assert.Equal(1, ArtworkCache.Count);
        Assert.Equal(1, ArtworkCache.LiveBitmapCount);
    }
}

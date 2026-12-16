using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;
using Noctis.Helpers;
using Noctis.Models;
using Noctis.Services.YouTube;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-16 (owner: "the labels at the top are very confusing, like the No video button and also
/// the buttons below that"): pictures of the Music Video from YouTube dialog for Drake's
/// "Whisper My Name" (the owner's case), dark, Light and at Interface Size 200 %, in each state
/// (automatic, the user's pick, off, saved). Real rendering only: NOCTIS_TEST_SKIA=1 and
/// NOCTIS_MVDIALOG_SHOTS_DIR set (NOCTIS_MVDIALOG_SHOTS_TAG prefixes the files).
/// </summary>
public class MusicVideoDialogShotsTests : IDisposable
{
    private readonly ITestOutputHelper _o;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "noctis-mvshots-" + Guid.NewGuid().ToString("N")[..8]);

    public MusicVideoDialogShotsTests(ITestOutputHelper o)
    {
        _o = o;
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private sealed class Source : IYouTubeVideoSource
    {
        public bool IsAvailable => true;
        public Task<IReadOnlyList<YouTubeVideoInfo>> SearchAsync(string query, int count, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<YouTubeVideoInfo>>(Results);
        public Task<YouTubeVideoInfo?> GetInfoAsync(string url, CancellationToken ct) => Task.FromResult<YouTubeVideoInfo?>(null);
        public Task<string> ResolveStreamUrlAsync(string videoId, int maxHeight, CancellationToken ct) => Task.FromResult(string.Empty);
    }

    internal static readonly YouTubeVideoInfo[] Results =
    {
        new("TopicTrack1", "Whisper My Name", "Drake", 223, 4_000_000),
        new("OfficialVi1", "Drake - Whisper My Name", "DrakeVEVO", 310, 20_000_000, true),
        new("LyricVideo1", "Drake - Whisper My Name (Lyrics)", "Lyrics Hub", 223, 900_000),
        new("LiveTake001", "Drake - Whisper My Name (Live at the O2)", "Drake", 260, 1_200_000, true),
    };

    internal static Track Song(string dir) => new()
    {
        Id = Guid.NewGuid(),
        Title = "Whisper My Name",
        Artist = "Drake",
        Duration = TimeSpan.FromSeconds(223),
        FilePath = Path.Combine(dir, "Whisper My Name.flac"),
    };

    private static Bitmap Thumb(int seed)
    {
        var bmp = new WriteableBitmap(new PixelSize(96, 54), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        using var fb = bmp.Lock();
        var rng = new Random(seed);
        byte r = (byte)rng.Next(40, 200), g = (byte)rng.Next(40, 200), b = (byte)rng.Next(40, 200);
        var row = new byte[fb.RowBytes];
        for (var y = 0; y < 54; y++)
        {
            for (var x = 0; x < 96; x++)
            {
                var shade = 0.5 + 0.5 * x / 96.0;
                row[x * 4] = (byte)(b * shade); row[x * 4 + 1] = (byte)(g * shade); row[x * 4 + 2] = (byte)(r * shade); row[x * 4 + 3] = 255;
            }
            System.Runtime.InteropServices.Marshal.Copy(row, 0, fb.Address + y * fb.RowBytes, row.Length);
        }
        return bmp;
    }

    [AvaloniaFact]
    public async Task Dialog_EveryState_SavePngs()
    {
        var shots = Environment.GetEnvironmentVariable("NOCTIS_MVDIALOG_SHOTS_DIR");
        if (!HeadlessTestApp.RealRendering || string.IsNullOrEmpty(shots)) return;
        var tag = Environment.GetEnvironmentVariable("NOCTIS_MVDIALOG_SHOTS_TAG") ?? "shot";
        Directory.CreateDirectory(shots);
        ArtistOverviewShotsTests.EnsureAppStyles();
        AddToPlaylistDialogTests.EnsureAppStyles();
        UiScale.Install();

        foreach (var (state, scale, light) in new[]
                 {
                     ("pick", 1.0, false), ("auto", 1.0, false), ("off", 1.0, false), ("saved", 1.0, false),
                     ("pick-light", 1.0, true), ("pick-ui200", 2.0, false), ("link", 1.0, false),
                 })
        {
            UiScale.SetFactor(scale);
            var store = new MusicVideoChoiceStore(Path.Combine(_dir, state + ".json"));
            var service = new MusicVideoStreamService(new Source(), store);
            var track = Song(_dir);
            var kept = Path.Combine(_dir, state + ".mp4");
            File.WriteAllBytes(kept, new byte[16]);
            var saver = new MusicVideoSaver(service, store, (id, h, p, ct) => Task.FromResult(kept), (t, f) => Task.FromResult<string?>(kept), (t, f) => { });
            if (state.StartsWith("pick") || state is "saved" or "link") service.SetUserVideo(track, Results[1]);
            if (state == "auto")
            {
                await service.FindForTrackAsync(track, autoFind: true, CancellationToken.None); // the automatic match
                if (service.GetChoice(track) is null) store.Set(new MusicVideoChoice { TrackKey = MusicVideoChoiceStore.KeyFor(track.Id), Kind = MusicVideoChoiceKind.Video, Source = MusicVideoChoiceSource.Auto, VideoId = Results[1].Id, VideoTitle = Results[1].Title });
            }
            if (state == "off") service.SetNoVideo(track);
            if (state == "saved") await saver.SaveAsync(track, 1080, null, CancellationToken.None);
            var vm = new MusicVideoPickerViewModel(track, service, thumbnail: null, download: (u, p, c) => Task.CompletedTask, saver: saver);
            await vm.SearchCommand.ExecuteAsync(null);
            for (var i = 0; i < vm.Results.Count; i++) vm.Results[i].Thumbnail = Thumb(i + 3);
            if (state == "link") vm.IsLinkPage = true;
            var win = new MusicVideoPickerDialog
            {
                DataContext = vm,
                RequestedThemeVariant = light ? ThemeVariant.Light : ThemeVariant.Dark,
                Width = 720 * scale, Height = 760 * scale,
            };
            try
            {
                win.Show();
                ArtistOverviewShotsTests.Pump(800);
                var path = Path.Combine(shots, $"{tag}-{state}.png");
                win.CaptureRenderedFrame()!.Save(path);
                _o.WriteLine(path);
            }
            finally
            {
                win.Close();
                UiScale.SetFactor(1.0);
            }
        }
    }
}

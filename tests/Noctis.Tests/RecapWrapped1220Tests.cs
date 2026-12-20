using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using SkiaSharp;
using Xunit;
using ShapePath = Avalonia.Controls.Shapes.Path;

namespace Noctis.Tests;

/// <summary>
/// 12-20 (owner): the listening story becomes "{year} Wrapped", its year by one rule for every
/// way in, and plays full screen with its controls in the corners only.
/// </summary>
[Collection("Localization")]
public class RecapWrapped1220Tests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"wrapped_test_{Guid.NewGuid():N}");

    public RecapWrapped1220Tests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    // ── The year rule ──

    [Theory]
    [InlineData(2026, 12, 1, 0, 0, 2026)]     // December 1: the new year's story, so far
    [InlineData(2026, 12, 31, 23, 59, 2026)]
    [InlineData(2026, 11, 30, 23, 59, 2025)]  // the last minute of November: last year's
    [InlineData(2027, 1, 1, 0, 0, 2026)]      // New Year: the year just finished
    [InlineData(2027, 1, 31, 23, 59, 2026)]
    [InlineData(2027, 2, 1, 0, 0, 2026)]
    [InlineData(2027, 6, 15, 12, 0, 2026)]
    public void StoryYear_DecemberThisYear_OtherwiseLastYear(int y, int m, int d, int h, int min, int expected)
    {
        Assert.Equal(expected, RecapSeason.StoryYear(new DateTime(y, m, d, h, min, 0), _ => true));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(6)]
    [InlineData(11)]
    public void StoryYear_LastYearTooLittle_IsThisYear(int month)
    {
        var asked = new List<int>();
        Assert.Equal(2027, RecapSeason.StoryYear(new DateTime(2027, month, 10), y => { asked.Add(y); return false; }));
        Assert.Equal(new[] { 2026 }, asked);
    }

    [Fact]
    public void StoryYear_December_NeverLooksAtTheListening()
    {
        Assert.Equal(2026, RecapSeason.StoryYear(new DateTime(2026, 12, 5), _ => throw new InvalidOperationException("asked")));
    }

    [Fact]
    public void IsEnough_IsTheStoryBuildersRule()
    {
        Assert.True(RecapSeason.IsEnough(new WrapStats { TotalPlays = RecapStoryBuilder.MinimumPlays, UniqueTracks = RecapStoryBuilder.MinimumSongs }));
        Assert.False(RecapSeason.IsEnough(new WrapStats { TotalPlays = RecapStoryBuilder.MinimumPlays - 1, UniqueTracks = 50 }));
        Assert.False(RecapSeason.IsEnough(new WrapStats { TotalPlays = 500, UniqueTracks = RecapStoryBuilder.MinimumSongs - 1 }));
    }

    // ── A small library and its listening ──

    private sealed class History : IPlayHistoryService
    {
        public History(IReadOnlyList<PlayHistoryEvent> events) => Events = events;
        public IReadOnlyList<PlayHistoryEvent> Events { get; }
        public Task PreloadAsync() => Task.CompletedTask;
        public void RecordPlay(Track track) { }
        public void RecordSkip(Track track) { }
        public Task FlushAsync() => Task.CompletedTask;
    }

    private string Cover(string name, SKColor a, SKColor b)
    {
        var path = Path.Combine(_dir, name + ".png");
        if (File.Exists(path)) return path;
        using var bmp = new SKBitmap(120, 120);
        using (var c = new SKCanvas(bmp))
        {
            c.Clear(a);
            using var p = new SKPaint { Color = b };
            c.DrawCircle(70, 50, 35, p);
        }
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Png, 90);
        File.WriteAllBytes(path, data.ToArray());
        return path;
    }

    private List<Track> Tracks()
    {
        var red = Cover("red", new SKColor(200, 50, 70), new SKColor(250, 200, 80));
        var blue = Cover("blue", new SKColor(30, 60, 160), new SKColor(220, 220, 240));
        Track T(string title, string artist, string album, string cover) => new()
        {
            Id = Guid.NewGuid(), Title = title, Artist = artist, Album = album, AlbumId = Guid.NewGuid(), Genre = "Hip-Hop",
            Codec = "Flac Audio", FilePath = Path.Combine(_dir, title + ".flac"), Duration = TimeSpan.FromMinutes(3),
            AlbumArtworkPath = cover, SampleRate = 44100, BitsPerSample = 16,
        };
        return new List<Track>
        {
            T("Lucid Dreams", "Juice WRLD", "Legends", red), T("Bandit", "Juice WRLD", "Legends", red),
            T("Hotline Bling", "Drake", "Views", blue), T("One Dance", "Drake", "Views", blue), T("Controlla", "Drake", "Views", blue),
        };
    }

    /// <summary><paramref name="sessions"/> sessions of five whole songs, one every 4 minutes, from
    /// <paramref name="from"/>, one every 9 days.</summary>
    private static List<PlayHistoryEvent> Log(IReadOnlyList<Track> tracks, DateTime from, int sessions, List<PlayHistoryEvent>? into = null)
    {
        var log = into ?? new List<PlayHistoryEvent>();
        for (var s = 0; s < sessions; s++)
            for (var i = 0; i < tracks.Count; i++)
            {
                var t = tracks[i];
                log.Add(new PlayHistoryEvent
                {
                    Id = Guid.NewGuid(), TrackId = t.Id, Title = t.Title, Artist = t.Artist,
                    PlayedAtUtc = from.AddDays(9 * s).AddHours(20).AddMinutes(4 * i).ToUniversalTime(),
                });
            }
        log.Sort((a, b) => a.PlayedAtUtc.CompareTo(b.PlayedAtUtc));
        return log;
    }

    private (List<Track> Tracks, FakeLibraryService Library) Lib()
    {
        var tracks = Tracks();
        var library = new FakeLibraryService();
        library.TrackList.AddRange(tracks);
        return (tracks, library);
    }

    private WrapArchiveService Archive() => new(Path.Combine(_dir, $"wrap_archive_{Guid.NewGuid():N}.json"));

    // ── The name everywhere: "2026 Wrapped" ──

    [AvaloniaFact]
    public void Name_IsTheYearThenWrapped_InEveryLanguage()
    {
        try
        {
            foreach (var culture in new[] { "en" }.Concat(Loc.KnownCultures))
            {
                Loc.Instance.SetCulture(culture);
                Assert.Equal("Wrapped", Loc.T("Recap.Name"));
                Assert.Equal(RecapSeason.PeriodOf(2026).Label(Loc.Instance.Culture) + " Wrapped", RecapOffer.NameOf(2026));
            }
        }
        finally { Loc.Instance.SetCulture("en"); }
        Assert.Equal("2026 Wrapped", RecapOffer.NameOf(2026));
    }

    [Fact]
    public async Task Offer_TurnsToTheNewYearByItself_AndFallsBackWhenLastYearHasTooLittle()
    {
        var (tracks, library) = Lib();
        var both = Log(tracks, new DateTime(2025, 2, 1), 6);
        Log(tracks, new DateTime(2026, 1, 3), 6, both);

        DateTime now = new(2026, 11, 30, 23, 0, 0);
        var offer = new RecapOffer(() => now);
        Assert.Equal(2025, offer.Year); // the clock's guess before any listening is read
        await offer.Refresh(new History(both), library.Tracks, Archive());
        Assert.Equal(2025, offer.Year);
        Assert.Equal("2025 Wrapped", offer.Name);

        now = new DateTime(2026, 12, 1, 0, 0, 0);
        await offer.Refresh(new History(both), library.Tracks, Archive());
        Assert.Equal(2026, offer.Year);

        // A new listener: nothing in 2025, so from January to November it is this year's.
        var onlyThisYear = Log(tracks, new DateTime(2026, 1, 3), 6);
        var fresh = new RecapOffer(() => new DateTime(2026, 6, 1));
        Assert.Equal(2025, fresh.Year);
        var raised = new List<string?>();
        fresh.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        await fresh.Refresh(new History(onlyThisYear), library.Tracks, Archive());
        Assert.Equal(2026, fresh.Year);
        Assert.Contains(nameof(RecapOffer.Name), raised);
    }

    private async Task<RecapViewModel> OpenAsync(List<PlayHistoryEvent> log, FakeLibraryService library, DateTime today,
        WrapPeriod? start = null, IRecapAudio? audio = null)
    {
        var vm = new RecapViewModel(new History(log), library, Archive(), start, _ => null, audio ?? new NullRecapAudio(), today, SKColors.Red);
        await vm.Loading;
        return vm;
    }

    [Fact]
    public async Task Story_OpenedWithoutAPeriod_FollowsTheYearRule()
    {
        var (tracks, library) = Lib();
        var both = Log(tracks, new DateTime(2025, 2, 1), 6);
        Log(tracks, new DateTime(2026, 1, 3), 6, both);

        var dec = await OpenAsync(both, library, new DateTime(2026, 12, 19));
        Assert.Equal(RecapSeason.PeriodOf(2026), dec.Period);
        Assert.Equal("2026 Wrapped", dec.StoryName);
        dec.Dispose();

        var march = await OpenAsync(both, library, new DateTime(2027, 3, 1));
        Assert.Equal(RecapSeason.PeriodOf(2026), march.Period);
        Assert.True(march.Story!.IsEnough);
        march.Dispose();

        // Nothing last year: this year.
        var fresh = await OpenAsync(Log(tracks, new DateTime(2027, 1, 3), 6), library, new DateTime(2027, 3, 1));
        Assert.Equal(RecapSeason.PeriodOf(2027), fresh.Period);
        Assert.True(fresh.Story!.IsEnough);
        Assert.Equal("2027 Wrapped", fresh.StoryName);
        fresh.Dispose();
    }

    [Fact]
    public async Task YearMenu_OffersTheYearsWithEnoughListening_NewestFirst_AndOpensOne()
    {
        var (tracks, library) = Lib();
        var log = Log(tracks, new DateTime(2024, 3, 1), 1); // 5 plays in 2024: too little
        Log(tracks, new DateTime(2025, 2, 1), 6, log);
        Log(tracks, new DateTime(2026, 1, 3), 6, log);
        var vm = await OpenAsync(log, library, new DateTime(2026, 12, 19));
        try
        {
            Assert.Equal(new[] { 2026, 2025 }, vm.YearOptions.Select(o => o.Year));
            Assert.Equal(new[] { "2026 Wrapped", "2025 Wrapped" }, vm.YearOptions.Select(o => o.Name));
            Assert.True(vm.YearOptions[0].IsCurrent);
            Assert.True(vm.HasYearChoice);

            vm.ShowYearCommand.Execute(2025);
            await vm.Loading;
            Assert.Equal(RecapSeason.PeriodOf(2025), vm.Period);
            Assert.Equal("2025 Wrapped", vm.StoryName);
            Assert.True(vm.YearOptions.Single(o => o.Year == 2025).IsCurrent);
        }
        finally { vm.Dispose(); }

        var one = await OpenAsync(Log(tracks, new DateTime(2026, 1, 3), 6), library, new DateTime(2026, 12, 19));
        Assert.False(one.HasYearChoice);
        one.Dispose();
    }

    // ── Full screen ──

    private static void EnsureApp()
    {
        var app = Application.Current!;
        if (app.Resources.TryGetResource("HeartFillIcon", null, out _)) return;
        app.Resources["InterSemiBold"] = FontFamily.Default;
        app.Resources.MergedDictionaries.Add(new ResourceInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Icons.axaml") });
        app.Styles.Add(new StyleInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Styles.axaml") });
    }

    private static bool PumpUntil(Func<bool> condition, int budgetMs = 5000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < budgetMs)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            if (condition()) return true;
            Thread.Sleep(5);
        }
        Dispatcher.UIThread.RunJobs();
        return condition();
    }

    private sealed record Rig(RecapDialog Win, RecapViewModel Vm, Window Host);

    /// <summary>The story full screen over a host window, opened as the app opens it.</summary>
    private Rig Open(List<PlayHistoryEvent>? log = null, IRecapAudio? audio = null)
    {
        EnsureApp();
        var (tracks, library) = Lib();
        log ??= Log(tracks, new DateTime(2026, 1, 3), 8);
        var vm = new RecapViewModel(new History(log), library, Archive(), null, _ => null, audio ?? new NullRecapAudio(),
            new DateTime(2026, 12, 19), SKColors.Red);
        var host = new Window { Width = 1280, Height = 800 };
        host.Show();
        var win = RecapDialog.Create(vm, host);
        // The corners stay unless a test asks for the idle fade (a slow step is not rest).
        win.IdleDelay = TimeSpan.FromMinutes(10);
        win.ShowDialog(host);
        Assert.True(PumpUntil(() => vm.HasStory && !vm.IsLoading && win.StoryView.Bounds.Width > 0));
        return new Rig(win, vm, host);
    }

    private static void CloseQuietly(Rig rig)
    {
        rig.Win.Close();
        PumpUntil(() => !rig.Win.IsVisible, 2000);
        rig.Vm.Dispose();
        rig.Host.Close();
    }

    private static Rect BoundsIn(Control c, Visual root) =>
        new(c.TranslatePoint(default, root)!.Value, c.Bounds.Size);

    [AvaloniaFact]
    public void Play_OpensBorderlessFullScreen_TheStoryOverTheWholeWindow_FadingIn()
    {
        EnsureApp();
        var (tracks, library) = Lib();
        var vm = new RecapViewModel(new History(Log(tracks, new DateTime(2026, 1, 3), 8)), library, Archive(), null, _ => null,
            new NullRecapAudio(), new DateTime(2026, 12, 19), SKColors.Red);
        var host = new Window { Width = 1280, Height = 800 };
        host.Show();
        var win = RecapDialog.Create(vm, host);
        Assert.Equal(WindowState.FullScreen, win.WindowState);
        Assert.Equal(WindowDecorations.None, win.WindowDecorations);
        Assert.False(win.ShowInTaskbar);
        Assert.Equal(0, win.Root.Opacity);
        win.ShowDialog(host);
        var seen = new List<double>();
        Assert.True(PumpUntil(() =>
        {
            seen.Add(win.Root.Opacity);
            return win.Root.Opacity >= 1;
        }, 3000), "never faded in");
        Assert.Contains(seen, o => o > 0.02 && o < 0.98); // a fade, not a cut
        Assert.True(PumpUntil(() => vm.HasStory && win.StoryView.Bounds.Width > 0));
        Assert.Equal(win.ClientSize, win.StoryView.Bounds.Size);
        Assert.Equal(0, win.StoryView.CornerRadius);
        Assert.Equal(Brushes.Black, win.Root.Background);
        CloseQuietly(new Rig(win, vm, host));
    }

    [AvaloniaFact]
    public void Close_FadesOut_ThenCloses_AndDisposesNothingEarly()
    {
        var rig = Open();
        Assert.True(PumpUntil(() => rig.Win.Root.Opacity >= 1, 3000));
        var closed = 0;
        rig.Win.Closed += (_, _) => closed++;
        rig.Win.CloseButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(0, closed); // the fade runs first
        var seen = new List<double>();
        Assert.True(PumpUntil(() => { seen.Add(rig.Win.Root.Opacity); return closed > 0; }, 3000), "never closed");
        Assert.Contains(seen, o => o > 0.02 && o < 0.98);
        Assert.Null(rig.Win.StoryView.Player);
        rig.Vm.Dispose();
        rig.Host.Close();
    }

    [AvaloniaFact]
    public void Corners_EachControlIsInItsCorner_RoundButtons36_GlyphsDeadCentre()
    {
        var rig = Open();
        try
        {
            var w = rig.Win;
            PumpUntil(() => false, 80);
            var size = w.ClientSize;
            // Top edge: the segments across the width.
            var strip = BoundsIn(w.ProgressStrip, w);
            Assert.True(strip.Top < 20 && strip.Width > size.Width * 0.9, $"strip {strip}");
            Assert.Equal(rig.Vm.Story!.Slides.Count, rig.Vm.Playback!.Count);
            // Top left: the name.
            Assert.True(w.NameText.IsEffectivelyVisible);
            Assert.Equal("2026 Wrapped", w.NameText.Text);
            var name = BoundsIn(w.NameText, w);
            Assert.True(name.Left < 60 && name.Top < 80, $"name {name}");
            // Top right: Mute then Close.
            var mute = BoundsIn(w.MuteButton, w);
            var close = BoundsIn(w.CloseButton, w);
            Assert.True(close.Right > size.Width - 40 && close.Top < 80 && mute.Right <= close.Left, $"mute {mute}, close {close}");
            // Bottom right: Previous, Play / Pause, Next, Share in a row.
            var row = new[] { w.PreviousButton, w.PlayPauseButton, w.NextButton, w.ShareButton }.Select(b => BoundsIn(b, w)).ToList();
            for (var i = 1; i < row.Count; i++) Assert.True(row[i - 1].Right <= row[i].Left, $"{i}: {row[i - 1]} then {row[i]}");
            Assert.True(row[^1].Right > size.Width - 40 && row[^1].Bottom > size.Height - 40, $"share {row[^1]}");
            // Bottom left: the song playing.
            Assert.True(w.NowPlayingRow.IsEffectivelyVisible);
            var song = BoundsIn(w.NowPlayingRow, w);
            Assert.True(song.Left < 60 && song.Bottom > size.Height - 60, $"song {song}");

            foreach (var b in new[] { w.MuteButton, w.CloseButton, w.PreviousButton, w.PlayPauseButton, w.NextButton, w.ShareButton })
            {
                Assert.Equal(36, b.Bounds.Width);
                Assert.Equal(36, b.Bounds.Height);
                foreach (var glyph in b.GetVisualDescendants().OfType<ShapePath>().Where(p => p.IsEffectivelyVisible))
                {
                    Assert.Equal(16, glyph.Bounds.Width);
                    var bc = b.TranslatePoint(new Point(18, 18), w)!.Value;
                    var gc = glyph.TranslatePoint(new Point(8, 8), w)!.Value;
                    Assert.True(Math.Abs(bc.X - gc.X) < 0.01 && Math.Abs(bc.Y - gc.Y) < 0.01, $"{b.Name}: glyph box off the disc's middle");
                    var g = glyph.Data!.Bounds;
                    Assert.True(Math.Abs(g.Center.X - 8) < 0.06 && Math.Abs(g.Center.Y - 8) < 0.06, $"{b.Name}: glyph middle {g.Center}");
                }
            }
            // With real rendering, the drawn glyph's pixels too (owner 12-12: dead centre).
            if (HeadlessTestApp.RealRendering)
            {
                rig.Vm.TogglePauseCommand.Execute(null); // a still story behind the discs
                PumpUntil(() => false, 80);
                var frame = w.CaptureRenderedFrame();
                Assert.NotNull(frame);
                foreach (var b in new[] { w.MuteButton, w.CloseButton, w.PreviousButton, w.PlayPauseButton, w.NextButton, w.ShareButton })
                {
                    var (dx, dy) = RoundGlyphCentring1212Tests.ContentOffset(frame!, b.TranslatePoint(default, w)!.Value, b.Bounds.Size, inset: 8);
                    Assert.True(Math.Abs(dx) <= 0.75 && Math.Abs(dy) <= 0.75, $"{b.Name}: drawn glyph off the middle by ({dx:0.##},{dy:0.##}) px");
                }
                rig.Vm.TogglePauseCommand.Execute(null);
            }
            // The other glyphs of the switching buttons (shown in other states) are centred too.
            foreach (var p in new[] { w.PlayGlyph, w.ReplayGlyph })
                Assert.True(Math.Abs(p.Data!.Bounds.Center.X - 8) < 0.06 && Math.Abs(p.Data.Bounds.Center.Y - 8) < 0.06, $"{p.Name} {p.Data.Bounds}");
        }
        finally { CloseQuietly(rig); }
    }

    private static void Click(Button b) => b.Command?.Execute(b.CommandParameter);

    [AvaloniaFact]
    public void Corners_EachButtonDoesItsJob_PlayAgainOnTheFinishedEndCard()
    {
        var rig = Open();
        try
        {
            var w = rig.Win;
            var vm = rig.Vm;
            Click(w.NextButton);
            Assert.Equal(1, vm.CurrentIndex);
            Click(w.PreviousButton);
            Assert.Equal(0, vm.CurrentIndex);

            Assert.True(w.PauseGlyph.IsVisible);
            Click(w.PlayPauseButton);
            Assert.True(vm.IsPaused);
            Assert.True(w.PlayGlyph.IsVisible && !w.PauseGlyph.IsVisible);
            Assert.Equal(Loc.T("Recap.PlayTip"), ToolTip.GetTip(w.PlayPauseButton));
            Click(w.PlayPauseButton);
            Assert.False(vm.IsPaused);

            var muted = vm.IsMuted;
            Click(w.MuteButton);
            Assert.NotEqual(muted, vm.IsMuted);
            Assert.Equal(Loc.T(vm.IsMuted ? "Recap.UnmuteTip" : "Recap.MuteTip"), ToolTip.GetTip(w.MuteButton));
            // Muted, nothing plays: the song's corner is empty (no "Nothing playing" words).
            if (vm.IsMuted) Assert.False(w.NowPlayingRow.IsVisible);
            Click(w.MuteButton);
            Assert.False(vm.IsMuted);
            Assert.True(w.NowPlayingRow.IsVisible);
            Assert.Equal(vm.Story!.Slides[vm.CurrentIndex].Clip!.Title, vm.NowPlaying!.Title);

            // The end card, played out: Play / Pause plays the story again.
            vm.JumpToSlide(vm.Story.Slides.Count - 1);
            Assert.False(w.NowPlayingRow.IsVisible); // the end card is silent
            vm.Tick(60000);
            Assert.True(vm.IsFinished);
            Assert.True(w.ReplayGlyph.IsVisible && !w.PlayGlyph.IsVisible && !w.PauseGlyph.IsVisible);
            Assert.Equal(Loc.T("Recap.ReplayTip"), ToolTip.GetTip(w.PlayPauseButton));
            Click(w.PlayPauseButton);
            Assert.Equal(0, vm.CurrentIndex);
            Assert.False(vm.IsFinished);
            Assert.True(w.PauseGlyph.IsVisible);
        }
        finally { CloseQuietly(rig); }
    }

    [AvaloniaFact]
    public void Keys_StepPauseMuteReplay_AndEscCloses()
    {
        var rig = Open();
        var w = rig.Win;
        var vm = rig.Vm;
        w.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None);
        w.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None);
        Assert.Equal(2, vm.CurrentIndex);
        w.KeyPressQwerty(PhysicalKey.ArrowLeft, RawInputModifiers.None);
        Assert.Equal(1, vm.CurrentIndex);
        w.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
        Assert.True(vm.IsPaused);
        var muted = vm.IsMuted;
        w.KeyPressQwerty(PhysicalKey.M, RawInputModifiers.None);
        Assert.NotEqual(muted, vm.IsMuted);
        w.KeyPressQwerty(PhysicalKey.M, RawInputModifiers.None);
        w.KeyPressQwerty(PhysicalKey.R, RawInputModifiers.None);
        Assert.Equal(0, vm.CurrentIndex);
        Assert.False(vm.IsPaused);
        var closed = false;
        w.Closed += (_, _) => closed = true;
        w.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        Assert.True(PumpUntil(() => closed, 3000));
        vm.Dispose();
        rig.Host.Close();
    }

    [AvaloniaFact]
    public void ASegmentClick_JumpsToItsSlide()
    {
        var rig = Open();
        try
        {
            var w = rig.Win;
            PumpUntil(() => false, 50);
            foreach (var target in new[] { 5, 2, 9 })
            {
                var seg = w.ProgressStrip.SegmentRect(target);
                var at = w.ProgressStrip.TranslatePoint(seg.Center, w)!.Value;
                w.MouseDown(at, MouseButton.Left);
                w.MouseUp(at, MouseButton.Left);
                Assert.Equal(target, rig.Vm.CurrentIndex);
            }
            // The gap between two segments counts for the nearer one.
            var a = w.ProgressStrip.SegmentRect(3);
            Assert.Equal(3, w.ProgressStrip.SlideAt(a.Right + RecapProgressStripGap / 2 - 0.5));
            Assert.Equal(4, w.ProgressStrip.SlideAt(a.Right + RecapProgressStripGap / 2 + 0.5));
        }
        finally { CloseQuietly(rig); }
    }

    private const double RecapProgressStripGap = Noctis.Controls.RecapProgressStrip.Gap;

    [AvaloniaFact]
    public void TheNameIsAMenuOfYears_WhenThereIsMoreThanOne()
    {
        var (tracks, _) = Lib();
        var rig = Open();
        try
        {
            // One year of listening: the name only.
            Assert.False(rig.Win.YearButton.IsVisible);
            Assert.True(rig.Win.NameText.IsVisible);
        }
        finally { CloseQuietly(rig); }

        var log = Log(tracks, new DateTime(2025, 2, 1), 6);
        Log(tracks, new DateTime(2026, 1, 3), 6, log);
        rig = Open(log);
        try
        {
            var w = rig.Win;
            Assert.True(w.YearButton.IsVisible);
            Assert.False(w.NameText.IsVisible);
            w.YearMenu.ShowAt(w.YearButton);
            Assert.True(PumpUntil(() => w.YearMenu.IsOpen));
            var items = w.YearMenu.Items.OfType<MenuItem>().ToList();
            Assert.Equal(new[] { "2026 Wrapped", "2025 Wrapped" }, items.Select(i => (string)i.Header!));
            Assert.Contains("current", items[0].Classes);
            // Seen live 12-20: the menu opened as an empty pill (the rows were in Items, none was on
            // screen) until the markup got the hidden first row the app's other filled menus have.
            // The headless host shows the rows either way, so this only guards their layout; the
            // live picture is the evidence for the fix.
            Assert.True(PumpUntil(() => items.All(i => i.IsEffectivelyVisible && i.Bounds.Height > 10 && i.Bounds.Width > 40)),
                "the year rows are not shown: " + string.Join(", ", items.Select(i => $"{i.Header} visible={i.IsEffectivelyVisible} {i.Bounds}")));
            items[1].RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
            w.YearMenu.Hide();
            Assert.True(PumpUntil(() => rig.Vm.Period == RecapSeason.PeriodOf(2025) && !rig.Vm.IsLoading && rig.Vm.Story?.Period == RecapSeason.PeriodOf(2025)));
            Assert.Contains("2025 Wrapped", w.YearButton.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text));
        }
        finally { CloseQuietly(rig); }
    }

    // ── Share ──

    /// <summary>A stand-in for ffmpeg: takes the frames, keeps its arguments, writes a file when
    /// its input ends.</summary>
    private sealed class FakeEncoder : IRecapEncoder
    {
        private readonly TaskCompletionSource<int> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public FakeEncoder(IReadOnlyList<string> args)
        {
            Args = args.ToList();
            File.WriteAllBytes(Args[^1], new byte[] { 1 });
            Input = new Sink(this);
        }
        public List<string> Args { get; }
        public Stream Input { get; }
        public Task<int> Exited => _exit.Task;
        public string ErrorTail => string.Empty;
        public void Kill() => _exit.TrySetResult(-1);
        public void Dispose() { }

        private sealed class Sink : MemoryStream
        {
            private readonly FakeEncoder _e;
            public Sink(FakeEncoder e) => _e = e;
            public override void Write(ReadOnlySpan<byte> buffer)
            {
                if (_e.Exited.IsCompleted) throw new IOException("The pipe has been ended.");
                Thread.Sleep(1);
            }
            public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
            protected override void Dispose(bool disposing)
            {
                _e._exit.TrySetResult(0);
                base.Dispose(disposing);
            }
        }
    }

    [AvaloniaFact]
    public async Task ShareMenu_HasTheFiveActions_AndEachDoesWhatItSays()
    {
        var rig = Open();
        var w = rig.Win;
        var vm = rig.Vm;
        try
        {
            var items = w.ShareMenu.Items.OfType<MenuItem>().ToList();
            Assert.Equal(new[] { "Save image", "Save all images", "Save video", "Save video without music", "Copy image" },
                items.Select(i => (string)i.Header!));
            void Press(string name) => items.Single(i => i.Name == name).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
            async Task Until(Func<bool> done)
            {
                var sw = Stopwatch.StartNew();
                while (!done() && sw.ElapsedMilliseconds < 20000)
                {
                    await Task.Delay(10);
                    Dispatcher.UIThread.RunJobs();
                }
                Assert.True(done());
            }

            // Save image: the slide on screen, 1080 x 1920, under the story's name.
            byte[]? saved = null;
            string? savedName = null;
            w.SavePng = async (_, png, fileName) => { saved = await png; savedName = fileName; return "Saved"; };
            vm.NextCommand.Execute(null);
            Press("SaveImageItem");
            await Until(() => saved != null);
            using (var codec = SKCodec.Create(new MemoryStream(saved!)))
            {
                Assert.Equal(1080, codec.Info.Width);
                Assert.Equal(1920, codec.Info.Height);
            }
            Assert.Equal(vm.FileNameFor(1), savedName);
            Assert.StartsWith("2026 Wrapped 02", savedName);
            await Until(() => vm.StatusLine == "Saved");
            Assert.True(w.StatusRow.IsVisible);

            // Save all images: every slide into the folder picked.
            var folder = Path.Combine(_dir, "all");
            Directory.CreateDirectory(folder);
            w.PickFolder = _ => Task.FromResult<string?>(folder);
            Press("SaveAllItem");
            await Until(() => Directory.GetFiles(folder, "*.png").Length == vm.Story!.Slides.Count && vm.StatusLine.Length > 0 && vm.StatusLine != "Saved");
            Assert.Equal(Loc.Plural("Recap.SavedImages", vm.Story!.Slides.Count), vm.StatusLine);

            // Copy image: the slide on screen to the clipboard.
            byte[]? copied = null;
            w.CopyPng = (_, png, _) => { copied = png; return Task.FromResult<string?>("Copied"); };
            Press("CopyItem");
            await Until(() => copied != null && vm.StatusLine == "Copied");

            // Save video: with the songs; Save video without music: silent ("-an").
            var ffmpeg = Path.Combine(_dir, "ffmpeg.exe");
            File.WriteAllText(ffmpeg, "");
            vm.FindFfmpeg = () => ffmpeg;
            vm.CheckFfmpeg = _ => Task.FromResult(RecapFfmpegState.Ready);
            var started = new List<FakeEncoder>();
            vm.VideoExporter = new RecapVideo((_, args) => { var e = new FakeEncoder(args); lock (started) started.Add(e); return e; },
                (_, _, _, _) => Task.FromResult(true));
            w.PickMp4 = (_, name) => Task.FromResult<string?>(Path.Combine(_dir, Guid.NewGuid().ToString("N") + name));
            foreach (var (item, silent) in new[] { ("SaveVideoItem", false), ("SaveVideoNoMusicItem", true) })
            {
                var before = started.Count;
                Press(item);
                await Until(() => started.Count > before && vm.IsSavingVideo);
                // Its progress and Cancel take Share's place.
                Assert.False(w.ShareButton.IsVisible);
                Assert.True(w.VideoProgressBox.IsVisible);
                Assert.Equal(silent, started[^1].Args.Contains("-an"));
                vm.CancelVideoCommand.Execute(null);
                await Until(() => !vm.IsSavingVideo);
                Assert.True(w.ShareButton.IsVisible);
                Assert.Equal(Loc.T("ShareLyrics.Cancelled"), vm.StatusLine);
            }
        }
        finally { CloseQuietly(rig); }
    }

    // ── Idle: the corners fade, the pointer hides ──

    [AvaloniaFact]
    public async Task Idle_CornersFadeOut_PointerHides_AnyMoveOrKeyBringsThemBack_NotWhilePausedOrAMenuIsOpen()
    {
        var rig = Open();
        var w = rig.Win;
        try
        {
            Assert.Equal(TimeSpan.FromSeconds(3), RecapDialog.DefaultIdleDelay);
            Assert.Equal(RecapDialog.DefaultIdleDelay, new RecapDialog().IdleDelay);
            // Short for the test, long enough that a slow step (real rendering) is not taken for rest.
            w.IdleDelay = TimeSpan.FromMilliseconds(1000);
            w.Wake();
            var seen = new List<double>();
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 4000 && !(w.IsIdle && w.Corners.Opacity <= 0))
            {
                await Task.Delay(8);
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                seen.Add(w.Corners.Opacity);
            }
            Assert.True(w.IsIdle, "never went idle");
            Assert.Equal(0, w.Corners.Opacity);
            Assert.Contains(seen, o => o > 0.02 && o < 0.98); // a fade, not a cut
            Assert.Same(FullScreenPointerIdle.HiddenCursor, w.Cursor);
            Assert.Same(FullScreenPointerIdle.HiddenCursor, w.StoryView.Cursor);
            Assert.False(w.Corners.IsHitTestVisible);

            // A move brings them back at once.
            w.MouseMove(new Point(300, 300));
            Assert.False(w.IsIdle);
            Assert.True(w.Corners.IsHitTestVisible);
            Assert.NotSame(FullScreenPointerIdle.HiddenCursor, w.Cursor);
            await WaitIdle(w);
            // So does a key.
            w.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None);
            Assert.False(w.IsIdle);

            // Paused: they stay.
            rig.Vm.TogglePauseCommand.Execute(null);
            await Task.Delay(1300);
            Assert.False(w.IsIdle);
            rig.Vm.TogglePauseCommand.Execute(null);
            await WaitIdle(w);
            w.MouseMove(new Point(320, 300));

            // A menu open: they stay.
            w.ShareMenu.ShowAt(w.ShareButton);
            await Task.Delay(1300);
            Assert.False(w.IsIdle);
            w.ShareMenu.Hide();
            await WaitIdle(w);
        }
        finally { CloseQuietly(rig); }
    }

    private static async Task WaitIdle(RecapDialog w)
    {
        var sw = Stopwatch.StartNew();
        while (!w.IsIdle && sw.ElapsedMilliseconds < 4000) await Task.Delay(10);
        Assert.True(w.IsIdle);
    }

    // ── What went ──

    [AvaloniaFact]
    public void TheSidePanel_TheSwitches_TheHelpAndThePaintedButtons_AreGone()
    {
        var rig = Open();
        try
        {
            foreach (var gone in new[] { "SidePanel", "KindBox", "PeriodBox", "SlideList", "WithMusicChoice", "WithoutMusicChoice",
                         "SaveAllButton", "ReplayButton", "CopyButton", "SaveVideoButton", "HitLayer", "EndSaveHit", "RecapCard" })
                Assert.Null(rig.Win.FindControl<Control>(gone));
            var words = rig.Win.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text ?? "").ToList();
            Assert.DoesNotContain(words, t => t.Contains("Posts with full songs") || t.Contains("Click the right half") || t == "Nothing playing");
            Assert.Empty(rig.Win.GetVisualDescendants().OfType<RadioButton>());
            Assert.Empty(rig.Win.GetVisualDescendants().OfType<ComboBox>());
        }
        finally { CloseQuietly(rig); }

        var en = System.Xml.Linq.XDocument.Load(Path.Combine(RepoRoot(), "src", "Noctis.UI", "Localization", "Strings.resx"))
            .Root!.Elements("data").Select(d => (string)d.Attribute("name")!).ToHashSet();
        foreach (var key in new[] { "Recap.Keys", "Recap.MusicNote", "Recap.WithMusic", "Recap.WithoutMusic", "Recap.Speed", "Recap.Slides", "Recap.Actions", "Recap.Period" })
            Assert.DoesNotContain(key, en);
        foreach (var key in new[] { "Recap.PreviousTip", "Recap.NextTip", "Recap.ShareTip", "Recap.YearsTip", "Recap.SaveVideoNoMusic", "Recap.CopyImage" })
            Assert.Contains(key, en);
    }

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            if (Directory.Exists(Path.Combine(dir.FullName, "src", "Noctis", "Views"))) return dir.FullName;
        throw new DirectoryNotFoundException("repo root");
    }

    /// <summary>Settings › Statistics: the story's row is its name and Play, no line under the name.</summary>
    [Fact]
    public void SettingsRow_IsTheNameAndPlay_WithoutTheLineUnderIt()
    {
        var axaml = File.ReadAllText(Path.Combine(RepoRoot(), "src", "Noctis", "Views", "SettingsView.axaml"));
        var start = axaml.IndexOf("x:Name=\"StatsStoryCard\"", StringComparison.Ordinal);
        Assert.True(start > 0);
        var block = axaml.Substring(start, axaml.IndexOf("</Border>", start, StringComparison.Ordinal) - start);
        Assert.Equal(1, System.Text.RegularExpressions.Regex.Matches(block, "<TextBlock Grid.Column=\"0\"").Count);
        Assert.Contains("vm:RecapOffer.Instance", block);
        Assert.DoesNotContain("Text=\"{loc:T Recap.OpenTip}\"", block);
    }
}

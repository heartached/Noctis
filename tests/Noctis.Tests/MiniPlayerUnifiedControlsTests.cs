using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using Noctis.Controls;
using Noctis.Helpers;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Owner 11-27: the mini player's forms (Bar, Card, Full Artwork, Lyrics) and designs (Pill,
/// Sleeve) are one system. Every one carries the same named controls, built from the same
/// shared classes and bound to the same commands; the time labels sit beside the seek bar,
/// whole, at the smallest sizes; the favourite heart follows the track both ways; the volume
/// row swaps into the seek slot and hands back; hidden forms stop animating; a closed mini
/// player's view model lets go of the shared player.
/// </summary>
[Collection("MetadataServiceStatics")]
public class MiniPlayerUnifiedControlsTests
{
    private readonly ITestOutputHelper _out;
    public MiniPlayerUnifiedControlsTests(ITestOutputHelper output) => _out = output;

    private sealed class StubLrcLib : ILrcLibService
    {
        public Task<LrcLibResult?> GetLyricsAsync(string artist, string trackName, double durationSeconds, CancellationToken ct = default) => Task.FromResult<LrcLibResult?>(null);
        public Task<List<LrcLibResult>> SearchLyricsAsync(string artist, string trackName, CancellationToken ct = default) => Task.FromResult(new List<LrcLibResult>());
    }
    private sealed class StubNetEase : INetEaseService
    {
        public Task<LrcLibResult?> SearchLyricsAsync(string artist, string trackName, double durationSeconds, CancellationToken ct = default) => Task.FromResult<LrcLibResult?>(null);
    }
    private sealed class StubMetadata : IMetadataService
    {
        public Track? ReadTrackMetadata(string filePath) => null;
        public Track? ReadTrackMetadata(string filePath, out byte[]? embeddedArt) { embeddedArt = null; return null; }
        public byte[]? ExtractAlbumArt(string filePath) => null;
        public bool WriteTrackMetadata(Track track) => false;
        public bool WriteTrackMetadata(Track track, string targetFilePath, string? titleOverride = null) => false;
        public bool WriteAlbumArt(string filePath, byte[]? imageData) => false;
        public bool WriteRating(string filePath, int rating, bool isDisliked) => false;
        bool IMetadataService.WriteAdvancedFields(string filePath, AdvancedTagIO.AdvancedFields fields, AdvancedTagIO.AdvancedFields original) => false;
        public AudioFileInfo? ReadFileInfo(string filePath) => null;
    }
    private sealed class NoOpPlayHistoryService : IPlayHistoryService
    {
        public IReadOnlyList<PlayHistoryEvent> Events => Array.Empty<PlayHistoryEvent>();
        public Task PreloadAsync() => Task.CompletedTask;
        public void RecordPlay(Track track) { }
        public void RecordSkip(Track track) { }
        public Task FlushAsync() => Task.CompletedTask;
    }

    private static void EnsureAppResources()
    {
        var app = Application.Current!;
        if (app.Resources.TryGetResource("SearchIcon", null, out _)) return;
        app.Resources.MergedDictionaries.Add(new ResourceInclude((Uri?)null) { Source = new Uri("avares://Noctis.UI/Assets/Icons.axaml") });
    }

    private static async Task PumpFor(int ms)
    {
        var end = Environment.TickCount64 + ms;
        while (Environment.TickCount64 < end)
        {
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(8);
        }
    }

    private static Track T(string title, TimeSpan? length = null) => new()
    {
        Title = title, Artist = "Artist " + title, FilePath = $@"C:\{title}.flac",
        Duration = length ?? TimeSpan.FromMinutes(3),
    };

    private static MiniPlayerViewModel CreateVm(out PlayerViewModel player, out FakeAudioPlayer audio)
    {
        EnsureAppResources();
        var library = new FakeLibraryService();
        audio = new FakeAudioPlayer();
        player = new PlayerViewModel(audio, library, new TestPersistenceService(), new FakeAnimatedCoverService());
        var lyrics = new LyricsViewModel(player, new StubLrcLib(), new StubNetEase(), new StubMetadata(), new TestPersistenceService(), library);
        var settings = new SettingsViewModel(new TestPersistenceService(), library, new NoOpPlayHistoryService());
        return new MiniPlayerViewModel(player, lyrics, settings, library);
    }

    /// <summary>Form under test: its name prefix, the style that selects it, and a window size.</summary>
    public static IEnumerable<object[]> Forms() => new[]
    {
        new object[] { "Bar", "Classic", 400.0, 84.0 },
        new object[] { "Card", "Classic", 340.0, 432.0 },
        new object[] { "Large", "Classic", 340.0, 520.0 },
        new object[] { "Lyrics", "Classic", 640.0, 412.0 },
        new object[] { "Pill", "Pill", 380.0, 84.0 },
        new object[] { "Sleeve", "Sleeve", 340.0, 344.0 },
    };

    /// <summary>Near the smallest size each form is reachable at (the window's minimum or the
    /// form's threshold, past the resize hysteresis), where clipping would show first, with a
    /// nine-minute track; and every canonical size with an hour-long one (widest labels).
    /// The headless test font is ~1.7x wider than Inter, so the room asserted is a floor.</summary>
    public static IEnumerable<object[]> LabelCases() => new[]
    {
        new object[] { "Bar", "Classic", 240.0, 84.0, 9, 24.0 },
        new object[] { "Card", "Classic", 210.0, 266.0, 9, 24.0 },
        new object[] { "Large", "Classic", 200.0, 300.0, 9, 24.0 },
        new object[] { "Lyrics", "Classic", 560.0, 340.0, 9, 24.0 },
        new object[] { "Sleeve", "Sleeve", 300.0, 340.0, 9, 24.0 },
        new object[] { "Bar", "Classic", 400.0, 84.0, 83, 40.0 },
        new object[] { "Card", "Classic", 340.0, 432.0, 83, 40.0 },
        new object[] { "Large", "Classic", 340.0, 520.0, 83, 40.0 },
        new object[] { "Lyrics", "Classic", 640.0, 412.0, 83, 40.0 },
        new object[] { "Sleeve", "Sleeve", 340.0, 344.0, 83, 40.0 },
    };

    private static MiniPlayerForm FormOf(string prefix) => prefix switch
    {
        "Bar" => MiniPlayerForm.Bar,
        "Card" => MiniPlayerForm.Card,
        "Large" => MiniPlayerForm.LargeIcon,
        "Lyrics" => MiniPlayerForm.Lyrics,
        "Pill" => MiniPlayerForm.Pill,
        _ => MiniPlayerForm.Sleeve,
    };

    private static async Task<(MiniPlayerWindow Win, MiniPlayerViewModel Vm, PlayerViewModel Player)> Open(
        string prefix, string style, double width, double height, Track? track = null, double scaling = 1)
    {
        var vm = CreateVm(out var player, out _);
        player.ReplaceQueueAndPlay(new List<Track> { track ?? T("Song"), T("Next one") }, 0);
        if (style != "Classic") vm.SetDesignCommand.Execute(style);
        var win = new MiniPlayerWindow { DataContext = vm, Width = width, Height = height };
        // Before Show, like a window opened on a 125% monitor (Avalonia.Headless).
        if (Math.Abs(scaling - 1) > 1e-9) win.SetRenderScaling(scaling);
        win.Show();
        await PumpFor(400);
        // A design opens at its canonical size; put the size under test back.
        win.Width = width; win.Height = height;
        await PumpFor(300);
        Assert.Equal(FormOf(prefix), vm.Form);
        return (win, vm, player);
    }

    private static Control FormRoot(MiniPlayerWindow win, string prefix) => prefix switch
    {
        "Large" => win.FindControl<Panel>("LargeIconFormRoot")!,
        _ => win.FindControl<Control>(prefix + "FormRoot")!,
    };

    /// <summary>Seek bars and the menu's volume bar, at 100 / 125 / 150 %.</summary>
    public static IEnumerable<object[]> LineEndCases()
    {
        foreach (var scale in new[] { 1.0, 1.25, 1.5 })
        {
            yield return new object[] { "Bar", "Classic", 400.0, 84.0, scale };
            yield return new object[] { "Bar", "Classic", 512.0, 84.0, scale };
            yield return new object[] { "Card", "Classic", 340.0, 432.0, scale };
            yield return new object[] { "Large", "Classic", 340.0, 520.0, scale };
            yield return new object[] { "Lyrics", "Classic", 640.0, 412.0, scale };
            yield return new object[] { "Sleeve", "Sleeve", 340.0, 344.0, scale };
            yield return new object[] { "Menu", "Classic", 400.0, 84.0, scale };
        }
    }

    /// <summary>
    /// Discord 12-10 ("progress bar isn't rounded on both sides", then the owner: "same with the
    /// volume"): the line's right end was square. The slider clips to its bounds, and with layout
    /// rounding the remainder (negative left margin) ran up to one device pixel past the slider's
    /// right edge (1 px at 100 % / 512 wide, 0.8 at 125 % at every width), so the clip cut its
    /// round end off. Both line parts must stay inside the slider, ends included.
    /// </summary>
    [AvaloniaTheory]
    [MemberData(nameof(LineEndCases))]
    public async Task SeekAndVolumeLines_EndInsideTheSlider_SoBothEndsStayRound(string prefix, string style, double w, double h, double scale)
    {
        var (win, _, player) = await Open(prefix == "Menu" ? "Bar" : prefix, style, w, h, scaling: scale);
        try
        {
            player.PositionFraction = 0.37;
            player.Volume = 37;
            Slider slider;
            if (prefix == "Menu")
            {
                var more = win.FindControl<Button>("BarMoreButton")!;
                more.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent, more));
                await PumpFor(400);
                Assert.True(win.FindControl<Avalonia.Controls.Primitives.Popup>("MorePopup")!.IsOpen);
                slider = win.FindControl<Slider>("MenuVolumeSlider")!;
            }
            else
            {
                await PumpFor(150);
                slider = win.FindControl<Slider>(prefix + "SeekSlider")!;
            }
            Assert.True(slider.ClipToBounds);
            Assert.True(slider.Bounds.Width > 50, $"{prefix} slider not laid out: {slider.Bounds}");

            Border Line(string part) => slider.GetVisualDescendants().OfType<RepeatButton>()
                .Single(r => r.Name == part).GetVisualDescendants().OfType<Border>().First();
            var played = Line("PART_DecreaseButton");
            var rest = Line("PART_IncreaseButton");
            var left = played.TranslatePoint(default, slider)!.Value.X;
            var right = rest.TranslatePoint(new Point(rest.Bounds.Width, 0), slider)!.Value.X;
            Assert.True(left >= -1e-6, $"{prefix} @{scale}: line starts at {left}, before the slider");
            Assert.True(right <= slider.Bounds.Width + 1e-6,
                $"{prefix} @{scale} w{w}: line ends at {right}, past the slider's {slider.Bounds.Width}: the clip cuts its round end");
            Assert.True(right >= slider.Bounds.Width - 0.5, $"{prefix} @{scale}: line stops short at {right} of {slider.Bounds.Width}");
        }
        finally { win.Close(); }
    }
    [AvaloniaTheory]
    [MemberData(nameof(Forms))]
    public async Task EveryForm_HasTheSameControls_FromTheSameClasses_OnTheSameCommands(string prefix, string style, double w, double h)
    {
        var (win, vm, player) = await Open(prefix, style, w, h);
        try
        {
            Button B(string name) => win.FindControl<Button>(prefix + name)
                ?? throw new Xunit.Sdk.XunitException($"{prefix}{name} missing");
            var expected = new List<(string Name, string Class, double Size, System.Windows.Input.ICommand? Command)>
            {
                ("MoreButton", "mini-more", 30, null),
                ("PrevButton", "mini-prev", 34, player.PreviousCommand),
                ("PlayButton", "mini-play", 38, player.PlayPauseCommand),
                ("NextButton", "mini-next", 34, player.NextCommand),
            };
            // Heart, shuffle and repeat are the "…" menu's top row on every form (owner 12-10).
            foreach (var name in new[] { "HeartButton", "ShuffleButton", "RepeatButton" })
                Assert.Null(win.FindControl<Button>(prefix + name));
            foreach (var (name, cls, size, command) in expected)
            {
                var b = B(name);
                Assert.True(b.IsEffectivelyVisible, $"{prefix}{name} hidden");
                Assert.Contains(cls, b.Classes);
                Assert.Equal(size, b.Bounds.Width, 1);
                Assert.Equal(size, b.Bounds.Height, 1);
                if (command != null) Assert.Same(command, b.Command);
                Assert.NotNull(ToolTip.GetTip(b));
            }
            // "…" sits on its round disc on every form, like the album / track pages' (12-10).
            Assert.Contains("glass-circle", B("MoreButton").Classes);

            // The Pill shows its progress as the ring around the cover; every other form seeks.
            var seek = win.FindControl<Slider>(prefix + "SeekSlider");
            if (prefix == "Pill")
            {
                Assert.Null(seek);
                Assert.NotNull(win.FindControl<Avalonia.Controls.Shapes.Arc>("PillProgressRing"));
            }
            else
            {
                Assert.True(seek!.IsEffectivelyVisible);
                Assert.Contains("mini-slider", seek.Classes);
                Assert.Contains("mini-seek", seek.Classes);
            }

            // Title first, artist second, inside the same info stack.
            var info = win.FindControl<StackPanel>(prefix + "InfoHost")!;
            var lines = info.GetVisualDescendants().OfType<MarqueeTextBlock>().ToList();
            Assert.Equal(2, lines.Count);
            Assert.Contains("mini-title", lines[0].Classes);
            Assert.Contains("mini-artist", lines[1].Classes);
            Assert.Equal("Song", lines[0].Text);
            Assert.Equal(14, lines[0].FontSize);
            Assert.Equal(12, lines[1].FontSize);

            // Elapsed and time-left labels on both sides of the seek bar (none on the Pill).
            var root = FormRoot(win, prefix);
            var times = root.GetVisualDescendants().OfType<TextBlock>()
                .Where(t => t.Classes.Contains("mini-time") && t.IsEffectivelyVisible).ToList();
            if (prefix == "Pill")
            {
                Assert.Empty(times);
                return;
            }
            Assert.Equal(2, times.Count);
            Assert.Equal("0:00", times.Single(t => t.Classes.Contains("mini-elapsed")).Text);
            Assert.Equal("-3:00", times.Single(t => t.Classes.Contains("mini-remaining")).Text);
        }
        finally { win.Close(); }
    }

    [AvaloniaTheory]
    [MemberData(nameof(LabelCases))]
    public async Task TimeLabels_SitWholeBesideTheSeekBar(string prefix, string style, double w, double h, int minutes, double minSeek)
    {
        var (win, vm, player) = await Open(prefix, style, w, h, T("Long", TimeSpan.FromMinutes(minutes)));
        try
        {
            await PumpFor(200);
            var seek = win.FindControl<Slider>(prefix + "SeekSlider")!;
            var row = (Grid)seek.GetVisualParent()!;
            var elapsed = row.Children.OfType<TextBlock>().Single(t => t.Classes.Contains("mini-elapsed"));
            var left = row.Children.OfType<TextBlock>().Single(t => t.Classes.Contains("mini-remaining"));
            Assert.Equal(minutes >= 60 ? "-1:23:00" : "-9:00", left.Text);
            var client = new Rect(win.ClientSize);
            Rect InWindow(Control c) => new(c.TranslatePoint(default, win)!.Value, c.Bounds.Size);
            foreach (var label in new[] { elapsed, left })
            {
                var r = InWindow(label);
                _out.WriteLine($"{prefix} {w}x{h}: {label.Text} at {r} (desired {label.DesiredSize.Width:0.0})");
                Assert.True(label.IsEffectivelyVisible);
                // Always shown, except on the one-row Bar (design B, 12-10): there they come up
                // while the pointer is over its thin seek line, and keep their room at rest.
                if (prefix != "Bar") Assert.Equal(1.0, label.Opacity, 3);
                Assert.True(label.Bounds.Width + 0.5 >= label.DesiredSize.Width, $"{label.Text} squeezed");
                Assert.True(client.Contains(r), $"{label.Text} {r} outside the window {client}");
                Assert.False(r.Intersects(InWindow(seek)), $"{label.Text} overlaps the seek bar");
            }
            Assert.True(seek.Bounds.Width >= minSeek, $"seek bar only {seek.Bounds.Width}");
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public async Task UnknownLength_ShowsNoCountdown()
    {
        var (win, vm, player) = await Open("Card", "Classic", 340, 432, T("Stream", TimeSpan.Zero));
        try
        {
            player.Duration = TimeSpan.Zero;
            await PumpFor(100);
            var left = win.FindControl<Grid>("CardFormRoot")!.GetVisualDescendants().OfType<TextBlock>()
                .Single(t => t.Classes.Contains("mini-remaining"));
            Assert.False(left.IsVisible);
            player.Duration = TimeSpan.FromMinutes(2);
            await PumpFor(50);
            Assert.True(left.IsVisible);
        }
        finally { win.Close(); }
    }

    // The heart is the "…" menu's (every form, 12-10): it follows the track both ways.
    [AvaloniaTheory]
    [InlineData("Bar", "Classic", 400.0, 84.0)]
    [InlineData("Large", "Classic", 340.0, 520.0)]
    [InlineData("Pill", "Pill", 380.0, 84.0)]
    public async Task Favourite_FollowsTheTrack_BothWays(string prefix, string style, double w, double h)
    {
        var track = T("Fav");
        var (win, vm, player) = await Open(prefix, style, w, h, track);
        try
        {
            var popup = win.FindControl<Avalonia.Controls.Primitives.Popup>("MorePopup")!;
            var button = ((Control)popup.Child!).GetLogicalDescendants().OfType<Button>()
                .Single(b => ReferenceEquals(b.Command, player.ToggleCurrentTrackFavoriteCommand));
            var heart = button.GetLogicalDescendants().OfType<HeartIcon>().Single();
            Assert.False(heart.IsFavorite);
            button.Command!.Execute(null);
            await PumpFor(50);
            Assert.True(track.IsFavorite);
            Assert.True(heart.IsFavorite);
            // Toggled from the main window (same track object): the mini heart follows.
            player.ToggleCurrentTrackFavoriteCommand.Execute(null);
            await PumpFor(50);
            Assert.False(track.IsFavorite);
            Assert.False(heart.IsFavorite);
        }
        finally { win.Close(); }
    }

    /// <summary>Design B (12-10): the volume is the "…" menu's slider; no form or design swaps
    /// its seek row for a volume row any more, and the slider follows the player.</summary>
    [AvaloniaTheory]
    [InlineData("Bar", "Classic", 400.0, 84.0)]
    [InlineData("Card", "Classic", 340.0, 432.0)]
    [InlineData("Large", "Classic", 340.0, 520.0)]
    [InlineData("Lyrics", "Classic", 640.0, 412.0)]
    [InlineData("Pill", "Pill", 380.0, 84.0)]
    [InlineData("Sleeve", "Sleeve", 340.0, 344.0)]
    public async Task Volume_IsTheMenusSlider_AndNoFormCarriesOne(string prefix, string style, double w, double h)
    {
        var (win, vm, player) = await Open(prefix, style, w, h);
        try
        {
            Assert.Null(win.FindControl<Slider>(prefix + "VolumeSlider"));
            var volume = win.FindControl<Slider>("MenuVolumeSlider")!;
            Assert.Same(volume, Assert.Single(win.VolumeSliders));
            player.Volume = 40;
            await PumpFor(60);
            Assert.Equal(40, volume.Value, 1);
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public async Task HiddenSleeve_DoesNotSpinItsDisc()
    {
        var (win, vm, player) = await Open("Card", "Classic", 340, 432);
        try
        {
            Assert.True(player.IsPlaying);
            var disc = win.FindControl<MediaArtwork>("SleeveDisc")!;
            Assert.False(disc.IsSpinning, "the hidden Sleeve disc kept the frame clock busy");

            vm.SetDesignCommand.Execute("Sleeve");
            await PumpFor(700);
            Assert.True(disc.IsSpinning);

            vm.SetDesignCommand.Execute("Pill");
            await PumpFor(700);
            Assert.False(disc.IsSpinning);
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public async Task DesignCards_UseTheThemeInk_AndClassicGlassStaysWhite()
    {
        var (win, vm, player) = await Open("Pill", "Pill", 380, 84);
        try
        {
            var pill = win.FindControl<Grid>("PillFormRoot")!;
            var bar = win.FindControl<Grid>("BarFormRoot")!;
            Assert.True(pill.TryFindResource("MiniGlyph", win.ActualThemeVariant, out var pillInk));
            Assert.True(bar.TryFindResource("MiniGlyph", win.ActualThemeVariant, out var barInk));
            Assert.True(win.TryFindResource("SystemControlForegroundBaseMediumHighBrush", win.ActualThemeVariant, out var theme));
            Assert.Same(theme, pillInk);
            Assert.Equal(Color.Parse("#D9FFFFFF"), ((ISolidColorBrush)barInk!).Color);
            // The unplayed seek track reads the palette, not a fixed white wash.
            Assert.True(pill.TryFindResource("MiniDrawerTrack", win.ActualThemeVariant, out var track));
            Assert.NotEqual(Color.Parse("#50FFFFFF"), ((ISolidColorBrush)track!).Color);
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public void Dispose_LetsGoOfTheSharedPlayer()
    {
        var vm = CreateVm(out var player, out _);
        player.ReplaceQueueAndPlay(new List<Track> { T("A"), T("B"), T("C") }, 0);
        vm.ToggleQueueDrawerCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        var rows = vm.QueuePreview.Count;

        vm.Dispose();
        player.AddNext(T("D"), announce: false);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(rows, vm.QueuePreview.Count); // a closed player's queue no longer rebuilds
        vm.Settings.IsMiniStyleSleeve = true;
        Assert.NotEqual(MiniPlayerForm.Sleeve, vm.Form); // nor follows the style picker
    }

    /// <summary>
    /// Position ticks: the seek row must not move while the clock runs (tabular digits keep the
    /// labels' width), and only the form on screen may listen. Measured in one run: the old
    /// arrangement (every form root bound to the view model) against the new one (hidden forms
    /// unbound, SetFormBound), each minus the view-model-only cost of the same ticks, so the
    /// numbers are what the mini player itself adds per tick. Pinned: the bound-only-visible
    /// cost stays well under the all-bound one.
    /// </summary>
    [AvaloniaFact]
    public async Task PositionTicks_TouchOnlyTheVisibleForm_AndLeaveTheSeekRowStill()
    {
        var (win, vm, player) = await Open("Card", "Classic", 340, 432, T("Clock", TimeSpan.FromMinutes(9)));
        try
        {
            var seek = win.FindControl<Slider>("CardSeekSlider")!;
            var root = win.FindControl<Grid>("CardFormRoot")!;
            var card = win.FormRoots[(int)MiniPlayerForm.Card];
            Assert.Same(root, card);
            const int ticks = 400;
            var tick = 0;

            (double Us, double Bytes) Run(bool layout)
            {
                // Warm the paths first, then measure.
                for (var w = 0; w < 50; w++) Step(layout);
                GC.Collect();
                var bytes = GC.GetAllocatedBytesForCurrentThread();
                var sw = Stopwatch.StartNew();
                for (var i = 0; i < ticks; i++) Step(layout);
                sw.Stop();
                return (sw.Elapsed.TotalMilliseconds / ticks * 1000,
                        (GC.GetAllocatedBytesForCurrentThread() - bytes) / (double)ticks);
            }
            void Step(bool layout)
            {
                var pos = TimeSpan.FromMilliseconds(tick++ * 250 % 500_000);
                player.Position = pos;
                player.PositionText = PlayerViewModel.FormatTime(pos);
                player.RemainingTimeText = PlayerViewModel.FormatTime(player.Duration - pos);
                player.PositionFraction = pos / player.Duration;
                if (layout) win.UpdateLayout();
            }

            // The view model alone (window unbound entirely): the player's own share.
            foreach (var r in win.FormRoots) r.DataContext = null;
            var vmOnly = Run(layout: true);
            // Before: every form bound, as the window used to be.
            foreach (var r in win.FormRoots) r.ClearValue(StyledElement.DataContextProperty);
            var allBound = Run(layout: true);
            // After: only the visible form bound (what the window does now).
            foreach (var r in win.FormRoots) if (!ReferenceEquals(r, card)) r.DataContext = null;
            var before = seek.Bounds;
            var visibleOnly = Run(layout: true);
            Assert.Equal(before.Width, seek.Bounds.Width, 3);
            Assert.True(root.IsMeasureValid);

            _out.WriteLine($"position tick, view model only: {vmOnly.Us:0} µs, {vmOnly.Bytes:0} B");
            _out.WriteLine($"position tick, all forms bound (before): {allBound.Us:0} µs, {allBound.Bytes:0} B; mini share {allBound.Us - vmOnly.Us:0} µs, {allBound.Bytes - vmOnly.Bytes:0} B");
            _out.WriteLine($"position tick, visible form only (after): {visibleOnly.Us:0} µs, {visibleOnly.Bytes:0} B; mini share {visibleOnly.Us - vmOnly.Us:0} µs, {visibleOnly.Bytes - vmOnly.Bytes:0} B");
            var beforeShare = allBound.Bytes - vmOnly.Bytes;
            var afterShare = visibleOnly.Bytes - vmOnly.Bytes;
            Assert.True(afterShare < beforeShare * 0.75, $"visible-only ticks allocate {afterShare:0} B vs {beforeShare:0} B all-bound");

            // And the window really runs that way: after a form change only the shown root is bound.
            win.Width = 420; win.Height = 188;
            await PumpFor(500);
            Assert.Equal(MiniPlayerForm.Bar, vm.Form);
            foreach (var r in win.FormRoots)
                Assert.Equal(ReferenceEquals(r, win.FindControl<Grid>("BarFormRoot")), r.DataContext != null);
        }
        finally { win.Close(); }
    }

    /// <summary>A track change with Card on screen: no hidden form asks for its artwork (their
    /// covers have no source at all), so nothing hidden is decoded.</summary>
    [AvaloniaFact]
    public async Task TrackChange_DecodesNoArtworkForHiddenForms()
    {
        var (win, vm, player) = await Open("Card", "Classic", 340, 432);
        try
        {
            var next = T("With cover");
            next.AlbumArtworkPath = @"C:\covers\with-cover.jpg";
            player.CurrentTrack = next;
            player.CurrentArtPath = next.AlbumArtworkPath; // what a track change with a cover sets
            await PumpFor(200);
            var card = win.FormRoots[(int)MiniPlayerForm.Card];
            foreach (var root in win.FormRoots.Where(r => !ReferenceEquals(r, card)))
            {
                foreach (var img in root.GetVisualDescendants().OfType<CachedImage>())
                    Assert.True(string.IsNullOrEmpty(img.SourcePath), $"{root.Name}: hidden cover still loads {img.SourcePath}");
                foreach (var art in root.GetVisualDescendants().OfType<MediaArtwork>())
                    Assert.True(string.IsNullOrEmpty(art.SourcePath), $"{root.Name}: hidden disc still loads {art.SourcePath}");
            }
            // The shown card does follow it.
            Assert.Contains(card.GetVisualDescendants().OfType<CachedImage>(), i => i.SourcePath == player.CurrentArtPath);
        }
        finally { win.Close(); }
    }

    // ── No quality tag (owner 11-27: "remove the lossless tag from the mini player") ──

    [AvaloniaTheory]
    [MemberData(nameof(Forms))]
    public async Task NoQualityTag_OnAnyForm(string prefix, string style, double w, double h)
    {
        var track = T("Lossless song");
        track.Codec = "FLAC";
        var (win, vm, player) = await Open(prefix, style, w, h, track);
        try
        {
            Assert.Equal("Lossless", track.AudioQualityBadge);
            Assert.DoesNotContain(win.GetVisualDescendants().OfType<TextBlock>(),
                t => t.IsEffectivelyVisible && t.Text == track.AudioQualityBadge);
            Assert.DoesNotContain(win.GetVisualDescendants().OfType<StyledElement>(),
                c => c.Classes.Contains("mini-quality"));
        }
        finally { win.Close(); }
    }

    // ── Interface Size, RTL text, narrow card with the menu open ─────────────

    /// <summary>The controls of one form that must never clip or overlap.</summary>
    private static List<(string Name, Rect Rect)> LayoutParts(MiniPlayerWindow win, string prefix)
    {
        Rect InWindow(Control c) => new(c.TranslatePoint(default, win)!.Value, c.Bounds.Size);
        var parts = new List<(string, Rect)>();
        foreach (var name in new[] { "HeartButton", "MoreButton", "ShuffleButton", "PrevButton", "PlayButton", "NextButton", "RepeatButton" })
            if (win.FindControl<Button>(prefix + name) is { IsEffectivelyVisible: true } b)
                parts.Add((name, InWindow(b)));
        // The Pill has no seek bar since 12-10 (its progress is the ring around the cover).
        if (win.FindControl<Slider>(prefix + "SeekSlider") is { } seek)
        {
            parts.Add(("Seek", InWindow(seek)));
            foreach (var t in ((Grid)seek.GetVisualParent()!).Children.OfType<TextBlock>().Where(t => t.IsEffectivelyVisible))
                parts.Add((t.Classes.Contains("mini-elapsed") ? "Elapsed" : "Remaining", InWindow(t)));
        }
        parts.Add(("Info", InWindow(win.FindControl<StackPanel>(prefix + "InfoHost")!)));
        return parts;
    }

    private static void AssertNoClipOrOverlap(MiniPlayerWindow win, string prefix, string context)
    {
        var client = new Rect(win.ClientSize).Inflate(0.5);
        var parts = LayoutParts(win, prefix);
        foreach (var (name, r) in parts)
            Assert.True(client.Contains(r), $"{context}: {name} {r} outside the window {client}");
        for (var i = 0; i < parts.Count; i++)
            for (var j = i + 1; j < parts.Count; j++)
            {
                var overlap = parts[i].Rect.Intersect(parts[j].Rect);
                Assert.True(overlap.Width * overlap.Height < 1,
                    $"{context}: {parts[i].Name} {parts[i].Rect} overlaps {parts[j].Name} {parts[j].Rect}");
            }
    }

    public static IEnumerable<object[]> FormsAtScales() =>
        Forms().SelectMany(f => new[] { 0.6, 1.0, 1.5 }.Select(scale => f.Append(scale).ToArray()));

    /// <summary>Interface Size (GitHub #145) leaves this window at 100% on purpose (its code sizes
    /// the window from its content in the same DIPs, UiScale.Exclude): at 60%, 100% and 150% the
    /// mini player lays out the same, with nothing clipped or overlapping.</summary>
    [AvaloniaTheory]
    [MemberData(nameof(FormsAtScales))]
    public async Task InterfaceSize_LeavesEveryFormWhole(string prefix, string style, double w, double h, double scale)
    {
        UiScale.Install();
        var saved = UiScale.Factor;
        UiScale.SetFactor(scale);
        try
        {
            var (win, vm, player) = await Open(prefix, style, w, h);
            try
            {
                Assert.True(UiScale.GetExclude(win));
                var applied = UiScale.GetApplied(win);
                Assert.True(applied == 0 || Math.Abs(applied - 1) < 0.001, $"the mini player was scaled to {applied}");
                AssertNoClipOrOverlap(win, prefix, $"{prefix} at {scale:P0}");
            }
            finally { win.Close(); }
        }
        finally { UiScale.SetFactor(saved); }
    }

    [AvaloniaTheory]
    [InlineData("Bar", "Classic", 400.0, 84.0)]
    [InlineData("Card", "Classic", 340.0, 432.0)]
    [InlineData("Pill", "Pill", 380.0, 84.0)]
    [InlineData("Sleeve", "Sleeve", 340.0, 344.0)]
    public async Task RightToLeftTitles_StayInTheirColumn_AndTrimWithAnEllipsis(string prefix, string style, double w, double h)
    {
        var track = T("placeholder");
        track.Title = "ای کاش می‌دانستی که چقدر دلم برایت تنگ شده است در این شب‌های بلند زمستانی";
        track.Artist = "محمدرضا شجریان و گروه آوای شیدا و همراهان همیشگی";
        var titleScroll = MarqueeTextBlock.GlobalMiniPlayerTitleScrollEnabled;
        var artistScroll = MarqueeTextBlock.GlobalMiniPlayerAlbumScrollEnabled;
        MarqueeTextBlock.GlobalMiniPlayerTitleScrollEnabled = false;
        MarqueeTextBlock.GlobalMiniPlayerAlbumScrollEnabled = false;
        try
        {
            var (win, vm, player) = await Open(prefix, style, w, h, track);
            try
            {
                await PumpFor(300);
                Rect InWindow(Control c) => new(c.TranslatePoint(default, win)!.Value, c.Bounds.Size);
                var info = win.FindControl<StackPanel>(prefix + "InfoHost")!;
                var infoRect = InWindow(info);
                foreach (var line in info.GetVisualDescendants().OfType<MarqueeTextBlock>())
                {
                    var r = InWindow(line);
                    Assert.True(r.X >= infoRect.X - 0.5 && r.Right <= infoRect.Right + 0.5,
                        $"{prefix}: line at {r} leaves its column {infoRect}");
                    var text = line.GetVisualDescendants().OfType<TextBlock>().First(t => t.Text == line.Text);
                    Assert.Equal(Avalonia.Media.TextTrimming.CharacterEllipsis, text.TextTrimming);
                    Assert.True(text.Bounds.Width <= info.Bounds.Width + 0.5);
                }
                AssertNoClipOrOverlap(win, prefix, $"{prefix} RTL");
            }
            finally { win.Close(); }
        }
        finally
        {
            MarqueeTextBlock.GlobalMiniPlayerTitleScrollEnabled = titleScroll;
            MarqueeTextBlock.GlobalMiniPlayerAlbumScrollEnabled = artistScroll;
        }
    }

    /// <summary>The owner's clipped "…:09": at the narrowest Bar, with the "…" menu open, both
    /// time labels sit wholly inside the card's rounded outline (the menu may cover them; the
    /// card edge never cuts them).</summary>
    [AvaloniaFact]
    public async Task NarrowestBar_WithTheMenuOpen_TimeLabelsStayInsideTheCard()
    {
        var (win, vm, player) = await Open("Bar", "Classic", 240, 140, T("Clock", TimeSpan.FromMinutes(61)));
        try
        {
            var more = win.FindControl<Button>("BarMoreButton")!;
            more.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await PumpFor(300);
            Assert.True(win.FindControl<Avalonia.Controls.Primitives.Popup>("MorePopup")!.IsOpen);

            var root = win.FindControl<Border>("RootBorder")!;
            var card = new Rect(root.TranslatePoint(default, win)!.Value, root.Bounds.Size).Deflate(root.BorderThickness.Left);
            var radius = root.CornerRadius.TopLeft;
            bool InsideRounded(Point p)
            {
                if (!card.Contains(p)) return false;
                var cx = Math.Clamp(p.X, card.Left + radius, card.Right - radius);
                var cy = Math.Clamp(p.Y, card.Top + radius, card.Bottom - radius);
                return (p.X - cx) * (p.X - cx) + (p.Y - cy) * (p.Y - cy) <= radius * radius;
            }
            var seek = win.FindControl<Slider>("BarSeekSlider")!;
            foreach (var label in ((Grid)seek.GetVisualParent()!).Children.OfType<TextBlock>())
            {
                var r = new Rect(label.TranslatePoint(default, win)!.Value, label.Bounds.Size);
                _out.WriteLine($"{label.Text}: {r} in card {card} r={radius}");
                Assert.True(label.Bounds.Width + 0.5 >= label.DesiredSize.Width, $"{label.Text} squeezed");
                foreach (var corner in new[] { r.TopLeft, r.TopRight, r.BottomLeft, r.BottomRight })
                    Assert.True(InsideRounded(corner), $"{label.Text} corner {corner} cut by the card edge");
            }
        }
        finally { win.Close(); }
    }

    // ── Per-monitor DPI (owner: main monitor 125%, left 100%, mini player dragged between) ──

    public static IEnumerable<object[]> FormsAtDpi() =>
        Forms().SelectMany(f => new[] { 1.25, 1.5, 2.0 }.Select(scale => f.Append(scale).ToArray()));

    /// <summary>
    /// A window on a 125% / 150% / 200% monitor (Avalonia.Headless SetRenderScaling before Show,
    /// as the repo's other DPI tests do): every form lays out whole (nothing clipped or
    /// overlapping), and the round buttons, slider, its thumb and the covers sit on whole device
    /// pixels — layout rounding snaps them, so no half-pixel soft edges.
    /// </summary>
    [AvaloniaTheory]
    [MemberData(nameof(FormsAtDpi))]
    public async Task HighDpi_EveryForm_IsWhole_AndSnapsToDevicePixels(string prefix, string style, double w, double h, double scale)
    {
        var (win, vm, player) = await Open(prefix, style, w, h, scaling: scale);
        try
        {
            Assert.Equal(scale, win.RenderScaling);
            AssertNoClipOrOverlap(win, prefix, $"{prefix} at {scale:P0}");

            bool OnPixels(Control c, out Rect px)
            {
                var r = new Rect(c.TranslatePoint(default, win)!.Value, c.Bounds.Size) * scale;
                px = r;
                static bool Whole(double v) => Math.Abs(v - Math.Round(v)) < 0.02;
                return Whole(r.X) && Whole(r.Y) && Whole(r.Right) && Whole(r.Bottom);
            }
            var root = FormRoot(win, prefix);
            var checks = new List<Control>();
            foreach (var name in new[] { "HeartButton", "MoreButton", "ShuffleButton", "PrevButton", "PlayButton", "NextButton", "RepeatButton", "SeekSlider" })
                if (win.FindControl<Control>(prefix + name) is { IsEffectivelyVisible: true } c) checks.Add(c);
            player.PositionFraction = 0.37; // an arbitrary thumb position
            win.UpdateLayout();
            if (win.FindControl<Slider>(prefix + "SeekSlider") is { } seek) // none on the Pill (12-10)
                checks.Add(seek.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.Thumb>().First());
            checks.AddRange(root.GetVisualDescendants().OfType<CachedImage>().Where(i => i.IsEffectivelyVisible && i.Width > 0 && i.Width < 200));
            foreach (var c in checks)
                Assert.True(OnPixels(c, out var px), $"{prefix} at {scale:P0}: {c.GetType().Name} {c.Name} on {px} (not whole device pixels)");

            // The window itself: the canonical size is whole device pixels at this scaling.
            var (cw, ch) = MiniPlayerViewModel.CanonicalSize(FormOf(prefix));
            Assert.Equal(Math.Round(cw * scale), cw * scale, 6);
            Assert.Equal(Math.Round(ch * scale), ch * scale, 6);

            // The "…" menu opens from its button at this scaling.
            win.FindControl<Button>(prefix + "MoreButton")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await PumpFor(250);
            var popup = win.FindControl<Avalonia.Controls.Primitives.Popup>("MorePopup")!;
            Assert.True(popup.IsOpen);
            Assert.Same(win.FindControl<Button>(prefix + "MoreButton"), popup.PlacementTarget);
        }
        finally { win.Close(); }
    }

    /// <summary>Every canonical size is a whole number of device pixels at 100/125/150/200%, so
    /// a jump into a form never lands on a fractional window size (a soft card edge).</summary>
    [Theory]
    [InlineData(1.0)]
    [InlineData(1.25)]
    [InlineData(1.5)]
    [InlineData(1.75)]
    [InlineData(2.0)]
    public void CanonicalSizes_AreWholeDevicePixels(double scale)
    {
        foreach (var form in Enum.GetValues<MiniPlayerForm>())
        {
            var (w, h) = MiniPlayerViewModel.CanonicalSize(form);
            Assert.True(Math.Abs(w * scale - Math.Round(w * scale)) < 1e-9, $"{form} width {w} at {scale}");
            Assert.True(Math.Abs(h * scale - Math.Round(h * scale)) < 1e-9, $"{form} height {h} at {scale}");
        }
    }

    /// <summary>
    /// The drawer's keep-on-screen shift is in screen pixels. It came back in DIPs and was
    /// applied to the pixel Position, so on a 125% monitor a Queue opened near the bottom moved
    /// the card up only 80% of the overflow: its bottom stayed under the taskbar, and the saved
    /// Y (Position + shift) was wrong by the rest.
    /// </summary>
    [Theory]
    [InlineData(1.0)]
    [InlineData(1.25)]
    [InlineData(1.5)]
    [InlineData(2.0)]
    public void DrawerShift_KeepsTheExpandedCardOnScreen_AtAnyScaling(double scale)
    {
        // A 1920x1080 @ scale monitor's work area (taskbar 48 px), the card near its bottom.
        var work = new PixelRect(0, 0, (int)(1920 * scale), (int)((1080 - 48) * scale));
        var cardDip = 188.0;
        var drawerDip = 200.0;
        var y = work.Bottom - (int)Math.Round(cardDip * scale) - 10; // 10 px above the taskbar
        var shift = MiniPlayerWindow.DrawerShiftPixels(y, cardDip + drawerDip, scale, work);
        var expandedBottom = y - shift + Math.Round((cardDip + drawerDip) * scale);
        Assert.Equal(work.Bottom, expandedBottom, 0.5);     // flush with the work area, not under it
        Assert.Equal(Math.Round(drawerDip * scale) - 10, shift, 0.5);
        // Room enough below: no shift. Taller than the screen: never above its top.
        Assert.Equal(0, MiniPlayerWindow.DrawerShiftPixels(100, cardDip + drawerDip, scale, work));
        Assert.Equal(40, MiniPlayerWindow.DrawerShiftPixels(40, 5000, scale, work));
    }

    /// <summary>A style switch between monitors: anchoring and the keep-on-screen clamp use the
    /// pixel size of the target at that monitor's scaling (a 125% monitor next to a 100% one).</summary>
    [Fact]
    public void StyleSwitch_Anchoring_UsesThatMonitorsScaling()
    {
        var left = new PixelRect(-1920, 0, 1920, 1040);          // 100%
        var main = new PixelRect(0, 0, 2400, 1300);              // 125% (1920x1040 DIPs)
        // Bar (420x188) parked in the main monitor's bottom-right corner → Sleeve (340x372).
        var barPx = MiniPlayerPlacement.ToPixels(420, 188, 1.25);
        var current = new PixelRect(main.Right - barPx.Width, main.Bottom - barPx.Height, barPx.Width, barPx.Height);
        var p = MiniPlayerPlacement.Anchored(current, 340, 372, 1.25, main);
        var sleevePx = MiniPlayerPlacement.ToPixels(340, 372, 1.25);
        Assert.Equal(new PixelPoint(main.Right - sleevePx.Width, main.Bottom - sleevePx.Height), p);
        // The same card on the 100% monitor, bottom-left corner.
        var barLeft = MiniPlayerPlacement.ToPixels(420, 188, 1.0);
        var q = MiniPlayerPlacement.Anchored(new PixelRect(left.X, left.Bottom - barLeft.Height, barLeft.Width, barLeft.Height),
            340, 372, 1.0, left);
        Assert.Equal(new PixelPoint(left.X, left.Bottom - 372), q);
    }

    /// <summary>A persistence whose settings calls do their (simulated) file work synchronously
    /// before returning, as PersistenceService does up to its first real await: parse, DPAPI,
    /// backup copy, ACL and serialize. Whatever thread calls it pays for that work.</summary>
    private sealed class SyncWorkPersistence : TestPersistenceService
    {
        public const int WorkMs = 60;
        public int UiThreadCalls;
        private readonly Thread _ui = Thread.CurrentThread;
        public override Task<AppSettings> LoadSettingsAsync() { Work(); return Task.FromResult(new AppSettings()); }
        public override Task SaveSettingsAsync(AppSettings settings) { Work(); return Task.CompletedTask; }
        private void Work()
        {
            if (Thread.CurrentThread == _ui) Interlocked.Increment(ref UiThreadCalls);
            Thread.Sleep(WorkMs);
        }
    }

    /// <summary>
    /// Owner's log: "[MiniMenu] CloseMorePopup … Popup.Closed", then UI.Stall blockedMs=274 and
    /// Slow.SettingsSave ms=289. Picking a design in the "…" menu saves settings at once
    /// (OnMiniPlayerStyleChanged → SaveAsync), and SaveAsync awaited the persistence calls from
    /// the UI thread, so their synchronous part (and every continuation without
    /// ConfigureAwait(false)) ran there. The file work now runs on the thread pool: a save
    /// whose persistence spends 3 × 60 ms working holds the UI thread for a few ms only.
    /// The loop never yields to the test runner, so every continuation the save posts back
    /// to the dispatcher is timed in RunJobs. Also prints a real PersistenceService's numbers.
    /// </summary>
    [AvaloniaFact]
    public void SettingsSave_RunsItsFileWorkOffTheUiThread()
    {
        var slow = new SyncWorkPersistence();
        var settings = new SettingsViewModel(slow, new FakeLibraryService(), new NoOpPlayHistoryService());
        Drain(() => settings.LoadAsync());
        Assert.True(settings.IsSettingsLoaded);
        slow.UiThreadCalls = 0;
        var samples = new List<double>();
        // The first two saves of a process also pay .NET's reflection warm-up for the
        // ~300-property merge (invoke stubs are built on a property's second use).
        foreach (var style in new[] { "Pill", "Sleeve", "Classic", "Pill", "Sleeve", "Classic" })
        {
            settings.MiniPlayerStyle = style;          // what the menu's design segment does
            samples.Add(Drain(() => settings.SaveAsync()));
        }
        _out.WriteLine($"save with {SyncWorkPersistence.WorkMs} ms synchronous file work per call, UI-thread ms: {string.Join(", ", samples.Select(s => s.ToString("0.0")))}");
        Assert.Equal(0, slow.UiThreadCalls);
        // Before the fix each save held the UI for the three calls' work (203-307 ms measured);
        // the bound leaves room for unrelated dispatcher jobs the drain also runs in-suite.
        Assert.True(samples.Skip(2).Max() < SyncWorkPersistence.WorkMs * 2,
            $"a save held the UI thread {samples.Skip(2).Max():0.0} ms");

        // The real service on a temp folder, for the record (no assertion: disk timing varies).
        var dir = Path.Combine(Path.GetTempPath(), "NoctisTests", "mini-save-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var persistence = new PersistenceService(dir);
            Drain(() => persistence.SaveSettingsAsync(new AppSettings()));
            var real = new SettingsViewModel(persistence, new FakeLibraryService(), new NoOpPlayHistoryService());
            Drain(() => real.LoadAsync());
            var realSamples = new List<double>();
            foreach (var style in new[] { "Pill", "Sleeve", "Classic", "Pill", "Sleeve", "Classic" })
            {
                real.MiniPlayerStyle = style;
                realSamples.Add(Drain(() => real.SaveAsync()));
            }
            _out.WriteLine($"real PersistenceService save, UI-thread ms: {string.Join(", ", realSamples.Select(s => s.ToString("0.0")))}");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }

        static double Drain(Func<Task> start)
        {
            var ui = Stopwatch.StartNew();
            var task = start();                       // the synchronous prefix runs on this thread
            double total = ui.Elapsed.TotalMilliseconds;
            while (!task.IsCompleted)
            {
                var s = Stopwatch.StartNew();
                Dispatcher.UIThread.RunJobs();
                total += s.Elapsed.TotalMilliseconds;
                Thread.Sleep(1);
                if (ui.Elapsed > TimeSpan.FromSeconds(20)) throw new TimeoutException("save never finished");
            }
            task.GetAwaiter().GetResult();
            return total;
        }
    }

    /// <summary>Real-Skia renders of the three styles for eyeballing: NOCTIS_TEST_SKIA=1 and
    /// NOCTIS_MINI_UNIFIED_SHOTS_DIR naming the folder.</summary>
    [AvaloniaFact]
    public async Task Shots_ThreeStyles()
    {
        var dir = Environment.GetEnvironmentVariable("NOCTIS_MINI_UNIFIED_SHOTS_DIR");
        if (!HeadlessTestApp.RealRendering || string.IsNullOrEmpty(dir)) return;
        Directory.CreateDirectory(dir);
        AddToPlaylistDialogTests.EnsureAppStyles();
        foreach (var (prefix, style, w, h) in new[]
                 {
                     ("Bar", "Classic", 400.0, 84.0), ("Card", "Classic", 340.0, 432.0),
                     ("Large", "Classic", 340.0, 520.0), ("Pill", "Pill", 380.0, 84.0),
                     ("Sleeve", "Sleeve", 340.0, 344.0),
                 })
        {
            var track = T("Midnight City (Extended Mix)", TimeSpan.FromSeconds(243));
            track.IsExplicit = true;
            var (win, vm, player) = await Open(prefix, style, w, h, track);
            try
            {
                win.Background = new SolidColorBrush(Color.Parse("#3A3F47"));
                player.ToggleShuffleCommand.Execute(null);
                player.ToggleCurrentTrackFavoriteCommand.Execute(null);
                player.PositionText = "1:33";
                player.RemainingTimeText = "2:30";
                player.PositionFraction = 0.38;
                await PumpFor(500);
                var path = Path.Combine(dir, $"{prefix.ToLowerInvariant()}.png");
                win.CaptureRenderedFrame()!.Save(path);
                _out.WriteLine(path);
            }
            finally { win.Close(); }
        }
    }
}

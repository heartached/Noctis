using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Pictures of the Wrap dialog's period pickers and the Statistics page's Top Playlists (12-05),
/// rendered from the real views: dark and Light, Interface Size 100% and 200%, a narrow page.
/// Real Skia only: runs with NOCTIS_TEST_SKIA=1 and NOCTIS_WRAP_SHOTS_DIR set. Never sent anywhere.
/// </summary>
[Collection("Localization")]
public class WrapPeriodShotsTests
{
    private readonly ITestOutputHelper _o;
    public WrapPeriodShotsTests(ITestOutputHelper o) => _o = o;

    private static void EnsureAppStyles()
    {
        var app = Application.Current!;
        if (app.Resources.TryGetResource("HeartFillIcon", null, out _)) return;
        app.Resources["InterSemiBold"] = FontFamily.Default;
        app.Resources.MergedDictionaries.Add(new ResourceInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Icons.axaml") });
        app.Styles.Add(new StyleInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Styles.axaml") });
    }

    /// <summary>The page icons (the Wrap header's PageLineRecap), merged by App.axaml in the app.</summary>
    private static void EnsurePageIcons()
    {
        var app = Application.Current!;
        if (!app.Resources.TryGetResource("PageLineRecap", null, out _))
            app.Resources.MergedDictionaries.Add(new ResourceInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/IconsPages.axaml") });
    }

    private static void Pump(int ms)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Thread.Sleep(5);
        }
        Dispatcher.UIThread.RunJobs();
    }

    private static void Wait(Task task)
    {
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (!task.IsCompleted && DateTime.UtcNow < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(2);
        }
        Dispatcher.UIThread.RunJobs();
        Assert.True(task.IsCompleted, "never finished");
    }

    private sealed class History : IPlayHistoryService
    {
        public History(IReadOnlyList<PlayHistoryEvent> events) => Events = events;
        public IReadOnlyList<PlayHistoryEvent> Events { get; }
        public Task PreloadAsync() => Task.CompletedTask;
        public void RecordPlay(Track track) { }
        public void RecordSkip(Track track) { }
        public Task FlushAsync() => Task.CompletedTask;
    }

    private static readonly string[] PlaylistNames = { "Late Night Drive", "Gym", "Sunday Morning Coffee", "Focus", "Rainy Days Mix" };

    /// <summary>The owner-like seed (160 days of plays); the newer half of them started from
    /// playlists, each playlist at its own time of day.</summary>
    internal static (StatisticsRevampShotsTests.Seed Seed, List<Playlist> Playlists, PlayHistoryEvent[] Events) Seeded()
    {
        var seed = StatisticsRevampShotsTests.OwnerLike();
        var playlists = PlaylistNames.Select(n => new Playlist { Name = n }).ToList();
        var events = seed.Events.Select(e => new PlayHistoryEvent
        {
            TrackId = e.TrackId, Title = e.Title, Artist = e.Artist, PlayedAtUtc = e.PlayedAtUtc, Skipped = e.Skipped,
        }).ToArray();
        for (var i = events.Length / 2; i < events.Length; i++)
        {
            var hour = events[i].PlayedAtUtc.ToLocalTime().Hour;
            var p = hour switch { < 6 => 0, < 9 => 1, < 12 => 2, < 17 => 3, _ => i % 3 == 0 ? 4 : 0 };
            if (i % 4 == 3) continue; // some plays started elsewhere
            events[i].PlaylistId = playlists[p].Id;
            events[i].PlaylistName = playlists[p].Name;
        }
        return (seed, playlists, events);
    }

    private void Theme(string theme)
    {
        var app = new Noctis.App { ThemeHost = Application.Current! };
        app.SetAccent("#C2185B");
        app.SetTheme(theme);
    }

    private void ResetTheme(Avalonia.Styling.ThemeVariant? old)
    {
        var host = Application.Current!;
        foreach (var layer in host.Resources.MergedDictionaries.OfType<Noctis.Helpers.ResourceLayer>().ToList())
            host.Resources.MergedDictionaries.Remove(layer);
        host.RequestedThemeVariant = old;
    }

    private void WrapShot(string dir, string name, string theme, double scale, WrapPeriodKind kind, int stepsBack = 0, bool charts = false)
    {
        var (seed, _, events) = Seeded();
        var old = Application.Current!.RequestedThemeVariant;
        Noctis.Helpers.UiScale.Install();
        Noctis.Helpers.UiScale.SetFactor(scale);
        Theme(theme);
        var archive = Path.Combine(Path.GetTempPath(), "noctis-wrap-shots-" + Guid.NewGuid().ToString("N") + ".json");
        var vm = new WrapViewModel(new History(events), seed.Library, new WrapArchiveService(archive), _ => null);
        var win = new WrapDialog(vm) { Width = 1920, Height = 1080 };
        try
        {
            win.Show();
            Wait(vm.Loading);
            Pump(300);
            vm.SelectedKind = vm.Kinds.Single(k => k.Kind == kind);
            Wait(vm.Loading);
            for (var i = 0; i < stepsBack; i++)
            {
                vm.PreviousPeriodCommand.Execute(null);
                Wait(vm.Loading);
            }
            Pump(1500);
            if (charts)
            {
                // The listening clock and the timeline at the top of the report.
                var scroll = win.FindControl<ScrollViewer>("ReportScroll")!;
                var clock = win.FindControl<Control>("ClockChart")!;
                scroll.Offset = new Vector(0, clock.TranslatePoint(default, (Visual)scroll.Content!)!.Value.Y - 40);
                Pump(600);
            }
            var path = Path.Combine(dir, name + ".png");
            win.CaptureRenderedFrame()!.Save(path);
            _o.WriteLine($"{path}: {vm.PeriodLabel} · {vm.Periods.Count} periods · {vm.PlaysDeltaText}");
        }
        finally
        {
            win.Close();
            vm.Dispose();
            Noctis.Helpers.UiScale.SetFactor(1.0);
            ResetTheme(old);
            try { File.Delete(archive); } catch { }
        }
    }

    private void PageShot(string dir, string name, string theme, double scale, double width, double height, ListeningPeriod period = ListeningPeriod.Last30Days)
    {
        var (seed, playlists, events) = Seeded();
        var old = Application.Current!.RequestedThemeVariant;
        Theme(theme);
        var vm = new StatisticsViewModel(seed.Library, new History(events)) { PlaylistSource = () => playlists };
        var view = new StatisticsView { DataContext = vm };
        var surface = new Border { Child = view };
        surface.Bind(Border.BackgroundProperty, surface.GetResourceObservable("AppMainBackground"));
        Control root = scale == 1 ? surface : new LayoutTransformControl { LayoutTransform = new ScaleTransform(scale, scale), Child = surface };
        var window = new Window { Width = width, Height = height, Content = root };
        try
        {
            window.Show();
            vm.Period = period;
            Wait(vm.RefreshAsync());
            Pump(400);
            // The Top Playlists card at the top of the picture.
            var card = view.FindControl<Border>("PlaylistsCard")!;
            var scroller = card.FindAncestorOfType<ScrollViewer>()!;
            scroller.Offset = new Vector(0, Math.Max(0, card.TranslatePoint(default, scroller.Content as Visual ?? scroller)!.Value.Y - 380 / scale));
            Pump(900);
            var path = Path.Combine(dir, name + ".png");
            window.CaptureRenderedFrame()!.Save(path);
            _o.WriteLine($"{path}: {vm.TopPlaylists.Count} playlists, note '{vm.PlaylistsNote}'");
        }
        finally
        {
            window.Close();
            ResetTheme(old);
        }
    }

    [AvaloniaFact]
    public void Shots()
    {
        var dir = Environment.GetEnvironmentVariable("NOCTIS_WRAP_SHOTS_DIR");
        if (!HeadlessTestApp.RealRendering || string.IsNullOrEmpty(dir)) return;
        Directory.CreateDirectory(dir);
        EnsureAppStyles();
        EnsurePageIcons();
        Loc.Instance.SetCulture("en");
        var oldCulture = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
        try
        {
            WrapShot(dir, "wrap-month-dark-100", Noctis.App.ThemeGray, 1, WrapPeriodKind.Month, stepsBack: 1);
            WrapShot(dir, "wrap-week-dark-100", Noctis.App.ThemeGray, 1, WrapPeriodKind.Week, stepsBack: 2);
            WrapShot(dir, "wrap-quarter-dark-100", Noctis.App.ThemeGray, 1, WrapPeriodKind.Quarter, stepsBack: 1, charts: true);
            WrapShot(dir, "wrap-alltime-dark-100", Noctis.App.ThemeGray, 1, WrapPeriodKind.AllTime, charts: true);
            WrapShot(dir, "wrap-week-charts-dark-100", Noctis.App.ThemeGray, 1, WrapPeriodKind.Week, stepsBack: 2, charts: true);
            WrapShot(dir, "wrap-month-dark-200", Noctis.App.ThemeGray, 2, WrapPeriodKind.Month, stepsBack: 1);
            WrapShot(dir, "wrap-half-light-100", Noctis.App.ThemeLight, 1, WrapPeriodKind.HalfYear);
            PageShot(dir, "page-playlists-dark-100", Noctis.App.ThemeGray, 1, 1400, 1000);
            PageShot(dir, "page-playlists-dark-200", Noctis.App.ThemeGray, 2, 1920, 1080);
            PageShot(dir, "page-playlists-light-narrow", Noctis.App.ThemeLight, 1, 760, 1100, ListeningPeriod.AllTime);
        }
        finally
        {
            CultureInfo.CurrentCulture = oldCulture;
            Loc.Instance.SetCulture("en");
        }
    }
}

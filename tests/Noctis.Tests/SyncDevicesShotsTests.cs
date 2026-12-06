using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Mobile.Services.Account;
using Noctis.Models;
using Noctis.Services;
using Noctis.Services.Sync;
using Noctis.ViewModels;
using Noctis.Views;
using SkiaSharp;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Pictures of the 12-05 sync batch (Discord 12-02): the Statistics device pill and the Play
/// History remove buttons, and the account card of a computer signed in to another computer.
/// Real Skia only: runs with NOCTIS_TEST_SKIA=1 and NOCTIS_SYNC_SHOTS_DIR set. Never sent anywhere.
/// </summary>
public class SyncDevicesShotsTests
{
    private readonly ITestOutputHelper _o;
    public SyncDevicesShotsTests(ITestOutputHelper o) => _o = o;

    private static void EnsureAppStyles()
    {
        var app = Application.Current!;
        if (app.Resources.TryGetResource("HeartFillIcon", null, out _)) return;
        app.Resources["InterSemiBold"] = FontFamily.Default;
        app.Resources.MergedDictionaries.Add(new ResourceInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Icons.axaml") });
        app.Styles.Add(new StyleInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Styles.axaml") });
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

    private static void Wait(System.Threading.Tasks.Task task)
    {
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (!task.IsCompleted && DateTime.UtcNow < deadline) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(2); }
        Dispatcher.UIThread.RunJobs();
        Assert.True(task.IsCompleted);
    }

    private void Capture(string dir, string name, string theme, double scale, double width, double height, Func<Control> build,
        Func<Control, Control>? crop, Action<Control>? ready)
    {
        var host = Application.Current!;
        var oldVariant = host.RequestedThemeVariant;
        var app = new Noctis.App { ThemeHost = host };
        try
        {
            app.SetAccent("#C2185B");
            app.SetTheme(theme);
            var content = build();
            var surface = new Border { Child = content };
            surface.Bind(Border.BackgroundProperty, surface.GetResourceObservable("AppMainBackground"));
            Control root = scale == 1 ? surface : new LayoutTransformControl { LayoutTransform = new ScaleTransform(scale, scale), Child = surface };
            var window = new Window { Width = width, Height = height * Math.Max(1, scale), Content = root };
            window.Show();
            Pump(400);
            ready?.Invoke(content);
            Pump(900);
            var full = Path.Combine(dir, $"_{name}-full.png");
            window.CaptureRenderedFrame()!.Save(full);
            var path = Path.Combine(dir, $"{name}.png");
            if (crop == null) File.Move(full, path, true);
            else
            {
                var area = crop(content);
                var origin = area.TranslatePoint(new Point(0, 0), window)!.Value;
                var end = area.TranslatePoint(new Point(area.Bounds.Width, area.Bounds.Height), window)!.Value;
                using var bmp = SKBitmap.Decode(full);
                var rect = SKRectI.Intersect(new SKRectI((int)origin.X - 16, (int)origin.Y - 16, (int)end.X + 16, (int)end.Y + 16), new SKRectI(0, 0, bmp.Width, bmp.Height));
                using var sub = new SKBitmap(rect.Width, rect.Height);
                bmp.ExtractSubset(sub, rect);
                using (var fs = File.Create(path)) SKImage.FromBitmap(sub).Encode(SKEncodedImageFormat.Png, 100).SaveTo(fs);
                File.Delete(full);
            }
            _o.WriteLine(path);
            window.Close();
        }
        finally
        {
            foreach (var layer in host.Resources.MergedDictionaries.OfType<Noctis.Helpers.ResourceLayer>().ToList())
                host.Resources.MergedDictionaries.Remove(layer);
            host.RequestedThemeVariant = oldVariant;
        }
    }

    private sealed class TestComputer(string name) : SecretProtector
    {
        public override string ComputerId => "pc-" + name;
        public override string Protect(string value) => "enc:test:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(value));
        public override string Unprotect(string value) => value.StartsWith("enc:test:", StringComparison.Ordinal)
            ? Encoding.UTF8.GetString(Convert.FromBase64String(value["enc:test:".Length..])) : string.Empty;
    }

    [AvaloniaFact]
    public void Shots()
    {
        var dir = Environment.GetEnvironmentVariable("NOCTIS_SYNC_SHOTS_DIR");
        if (!HeadlessTestApp.RealRendering || string.IsNullOrEmpty(dir)) return;
        Directory.CreateDirectory(dir);
        EnsureAppStyles();
        foreach (var (theme, tag) in new[] { (Noctis.App.ThemeGray, "dark"), (Noctis.App.ThemeLight, "light") })
        {
            StatsShot(dir, $"stats-history-{tag}", theme, 1);
            AccountShot(dir, $"account-linked-{tag}", theme, 1);
        }
        StatsShot(dir, "stats-history-scale200", Noctis.App.ThemeGray, 2);
        AccountShot(dir, "account-linked-scale200", Noctis.App.ThemeGray, 2);
    }

    private void StatsShot(string dir, string name, string theme, double scale)
    {
        var root = Path.Combine(Path.GetTempPath(), "NoctisTests", "sync-shots-" + Guid.NewGuid().ToString("N"));
        var library = new FakeLibraryService();
        var log = new PlayHistoryService(Path.Combine(root, "play_history.json"));
        var noon = DateTime.Today.AddHours(12).ToUniversalTime();
        var songs = new[] { ("Northbound", "Mara Vale", (string?)null), ("Velvet Static", "Theo Quill", "desktop-b"), ("Paper Moons", "Iris Kane", "phone-1"), ("Golden Hours", "Mara Vale", null) };
        var i = 0;
        foreach (var (title, artist, device) in songs)
        {
            var t = new Track { Title = title, Artist = artist, Album = title + " (Album)" };
            library.TrackList.Add(t);
            for (var k = 0; k < 3; k++) log.RecordPlay(t, noon.AddHours(-(i++ * 2)).AddDays(-k), device);
        }
        // A long name: the row's device label trims with an ellipsis.
        log.NameDevices(new Dictionary<string, string> { ["desktop-b"] = "Studio PC", ["phone-1"] = "Galaxy S23 Ultra in the living room" });
        var vm = new StatisticsViewModel(library, log) { OwnDeviceIds = () => Array.Empty<string>(), Period = ListeningPeriod.AllTime };
        Capture(dir, name, theme, scale, 1300, 1500, () => new StatisticsView { DataContext = vm }, null, view =>
        {
            Wait(vm.RefreshAsync());
            vm.SelectedTab = StatisticsViewModel.TabHistory;
            Pump(300);
            // The x of the first play row and day heading, as the pointer over them shows it.
            foreach (var g in view.GetVisualDescendants().OfType<Grid>().Where(g => g.Classes.Contains("stats-removable")).Take(2))
                ((Avalonia.Controls.IPseudoClasses)g.Classes).Set(":pointerover", true);
        });
    }

    private void AccountShot(string dir, string name, string theme, double scale)
    {
        var root = Path.Combine(Path.GetTempPath(), "NoctisTests", "sync-shots-" + Guid.NewGuid().ToString("N"));
        var persistence = new PersistenceService(root);
        var protector = new TestComputer("B");
        // A link as SignInAsync leaves it, after one sync.
        var account = new ComputerLinkAccount
        {
            ServerUrl = "https://192.168.1.20:4747", Fingerprint = "AB:CD", UserName = "alice", DeviceId = "computer-0123456789abcdef",
            DeviceName = "Laptop", ServerName = "Studio PC", ProtectedKey = protector.Protect("key"), LastSyncUtc = DateTime.UtcNow.AddMinutes(-4),
        };
        Directory.CreateDirectory(Path.Combine(root, "sync"));
        File.WriteAllText(Path.Combine(root, "sync", $"computer-link-{protector.ComputerId}.json"), JsonSerializer.Serialize(account));
        var settings = new AppSettings();
        var library = new FakeLibraryService();
        var ledger = new LibrarySyncService(() => settings, persistence);
        var link = new ComputerLinkService(library, persistence, ledger, new Noctis.Services.Server.LibraryServerAdapter(library, persistence, new PlayHistoryService(Path.Combine(root, "ph.json"))),
            NoctisHandlers.Sockets, protector);
        var vm = new SettingsViewModel(persistence, library, new PlayHistoryService(Path.Combine(root, "ph2.json"))) { ComputerLink = link };
        Wait(vm.LoadAsync());
        Capture(dir, name, theme, scale, 1060, 1400, () => new SettingsView { DataContext = vm },
            v => v.GetVisualDescendants().OfType<Control>().First(c => c.Name == "LinkedAccountInfo").GetVisualAncestors().OfType<Border>().First(b => b.Classes.Contains("setting-row")),
            _ =>
            {
                vm.SelectedSettingsTab = SettingsViewModel.TabAccountDevices;
                vm.RefreshComputerLinkState();
                Pump(300);
            });
        Assert.True(vm.IsLinkedAccountVisible);
    }
}

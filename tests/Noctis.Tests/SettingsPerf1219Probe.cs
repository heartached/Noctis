using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Avalonia.LogicalTree;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Opt-in probe (12-19 Settings perf sweep): what each Settings path costs on the UI thread
/// (view-model construction, first open, every tab's first and second visit, a search keystroke,
/// a scroll step, a language switch). Runs only with NOCTIS_SETTINGS_PERF_PROBE set to an output
/// file; every number is the median of several runs (ms, UI-thread bytes, visuals).
/// </summary>
[Collection("Localization")]
public class SettingsPerf1219Probe : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "NoctisTests", Guid.NewGuid().ToString("N"));
    private static string? OutFile => Environment.GetEnvironmentVariable("NOCTIS_SETTINGS_PERF_PROBE");
    private readonly List<string> _report = new();

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    private static void EnsureAppStyles()
    {
        var app = Application.Current!;
        if (app.Resources.TryGetResource("HeartFillIcon", null, out _)) return;
        app.Resources["InterSemiBold"] = FontFamily.Default;
        app.Resources.MergedDictionaries.Add(new ResourceInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Icons.axaml") });
        app.Styles.Add(new StyleInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Styles.axaml") });
    }

    private static void Settle(Window w)
    {
        Dispatcher.UIThread.RunJobs();
        w.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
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

    private static double Median(List<double> xs)
    {
        var s = xs.OrderBy(x => x).ToList();
        return s.Count == 0 ? 0 : s[s.Count / 2];
    }

    private static string Stat(List<double> xs) =>
        $"median {Median(xs):F2} (min {xs.Min():F2}, max {xs.Max():F2}, n={xs.Count})";

    private readonly struct Cost
    {
        private readonly long _t = Stopwatch.GetTimestamp();
        private readonly long _b = GC.GetAllocatedBytesForCurrentThread();
        public Cost() { }
        public (double Ms, double Kb) Stop() =>
            (Stopwatch.GetElapsedTime(_t).TotalMilliseconds, (GC.GetAllocatedBytesForCurrentThread() - _b) / 1024.0);
    }

    private async Task<SettingsViewModel> NewVmAsync()
    {
        var library = new FakeLibraryService();
        for (var i = 0; i < 3; i++)
            library.TrackList.Add(new Track { Id = Guid.NewGuid(), Title = $"Song {i}", FilePath = $"/music/{i}.flac" });
        var vm = new SettingsViewModel(new PersistenceService(_root), library, new NullHistory());
        await vm.LoadAsync();
        return vm;
    }

    private void Write()
    {
        if (OutFile is { } f) File.AppendAllLines(f, _report);
    }

    [AvaloniaFact]
    public async Task Probe_ConstructAndOpen()
    {
        if (OutFile is null) return;
        EnsureAppStyles();
        _report.Add($"── {DateTime.Now:HH:mm:ss} construct + first open (headless, Skia={HeadlessTestApp.RealRendering}) ──");
        await NewVmAsync(); // JIT
        var ctorMs = new List<double>(); var ctorKb = new List<double>();
        var loadMs = new List<double>();
        for (var i = 0; i < 7; i++)
        {
            var c = new Cost();
            var vm = new SettingsViewModel(new PersistenceService(_root), new FakeLibraryService(), new NullHistory());
            var (ms, kb) = c.Stop();
            ctorMs.Add(ms); ctorKb.Add(kb);
            var l = Stopwatch.StartNew();
            await vm.LoadAsync();
            loadMs.Add(l.Elapsed.TotalMilliseconds);
        }
        _report.Add($"VM ctor ms {Stat(ctorMs)}; KB {Stat(ctorKb)}; LoadAsync ms {Stat(loadMs)}");

        var buildMs = new List<double>(); var buildKb = new List<double>();
        var openMs = new List<double>(); var openKb = new List<double>();
        int visuals = 0, logical = 0, inTree = 0;
        for (var i = 0; i < 6; i++)
        {
            var vm = await NewVmAsync();
            var c = new Cost();
            var view = new SettingsView { DataContext = vm };
            var (ms, kb) = c.Stop();
            var window = new Window { Width = 1200, Height = 800, RequestedThemeVariant = ThemeVariant.Dark };
            window.Show();
            Settle(window);
            c = new Cost();
            window.Content = view;
            var (ams, akb) = c.Stop();
            var c2 = new Cost();
            window.UpdateLayout();
            var (lms, lkb) = c2.Stop();
            var c3 = new Cost();
            Dispatcher.UIThread.RunJobs();
            var (jms, jkb) = c3.Stop();
            Settle(window);
            var (oms, okb) = c.Stop();
            if (i > 0) _report.Add($"  open split: attach {ams:F1} ms {akb:F0} KB | layout {lms:F1} ms {lkb:F0} KB | jobs {jms:F1} ms {jkb:F0} KB");
            if (i > 0) { buildMs.Add(ms); buildKb.Add(kb); openMs.Add(oms); openKb.Add(okb); }
            visuals = view.GetVisualDescendants().Count();
            if (i == 5)
            {
                // Where the first open's visuals are: each named control's own visual subtree.
                foreach (var named in view.GetVisualDescendants().OfType<Control>()
                             .Where(c => !string.IsNullOrEmpty(c.Name) && !c.Name!.StartsWith("PART_"))
                             .Select(c => (c.Name, Count: c.GetVisualDescendants().Count(), Visible: c.IsEffectivelyVisible))
                             .OrderByDescending(x => x.Count).Take(14))
                    _report.Add($"  first open: {named.Name} {named.Count} visuals (shown {named.Visible})");
            }
            inTree = view.GetLogicalDescendants().Count();
            logical = SettingsView.TabPanels.Sum(t => view.FindControl<Control>(t.PanelName)!.GetLogicalDescendants().Count() + 1);
            window.Close();
        }
        _report.Add($"new SettingsView ms {Stat(buildMs)}; KB {Stat(buildKb)}");
        _report.Add($"attach + first layout (General) ms {Stat(openMs)}; KB {Stat(openKb)}; visuals in tree {visuals}; logical in tree {inTree}; logical in all 13 pages {logical}");
        Write();
    }

    [AvaloniaFact]
    public async Task Probe_TabSwitches()
    {
        if (OutFile is null) return;
        EnsureAppStyles();
        var keep = SettingsView.WarmUpEnabled;
        SettingsView.WarmUpEnabled = false;
        try
        {
            _report.Add($"── {DateTime.Now:HH:mm:ss} tab switches, warm-up off (first / second visit; 4 fresh views, median) ──");
            var first = new Dictionary<string, List<(double, double, int)>>();
            var second = new Dictionary<string, List<(double, double, int)>>();
            for (var run = 0; run < 5; run++)
            {
                var vm = await NewVmAsync();
                var view = new SettingsView { DataContext = vm };
                var window = new Window { Width = 1200, Height = 800, Content = view, RequestedThemeVariant = ThemeVariant.Dark };
                window.Show();
                Settle(window);
                Pump(50);
                foreach (var pass in new[] { first, second })
                {
                    foreach (var (tab, _) in SettingsView.TabPanels)
                    {
                        if (tab == SettingsViewModel.TabGeneral && pass == first) continue;
                        var before = view.GetVisualDescendants().Count();
                        var c = new Cost();
                        vm.SelectedSettingsTab = tab;
                        Settle(window);
                        var (ms, kb) = c.Stop();
                        var after = view.GetVisualDescendants().Count();
                        if (run > 0)
                        {
                            if (!pass.TryGetValue(tab, out var l)) pass[tab] = l = new();
                            l.Add((ms, kb, after - before));
                        }
                        Pump(30);
                    }
                }
                window.Close();
            }
            foreach (var (tab, _) in SettingsView.TabPanels)
            {
                string Line(Dictionary<string, List<(double Ms, double Kb, int V)>> d) =>
                    d.TryGetValue(tab, out var l)
                        ? $"{Median(l.Select(x => x.Ms).ToList()),7:F1} ms {Median(l.Select(x => x.Kb).ToList()),8:F0} KB +{l[0].V,5} visuals"
                        : "(start page)";
                _report.Add($"{tab,-22} first: {Line(first)} | second: {Line(second)}");
            }
        }
        finally { SettingsView.WarmUpEnabled = keep; }
        Write();
    }

    /// <summary>Warm-up on: every page built in idle slices first, then each tab's first visit.</summary>
    [AvaloniaFact]
    public async Task Probe_TabSwitchesAfterWarmUp()
    {
        if (OutFile is null) return;
        EnsureAppStyles();
        var keep = SettingsView.WarmUpEnabled;
        SettingsView.WarmUpEnabled = true;
        SettingsView.RecordWarmSlices = true;
        try
        {
            _report.Add($"── {DateTime.Now:HH:mm:ss} first visits after the warm-up (4 fresh views, median) ──");
            var visits = new Dictionary<string, List<(double Ms, double Kb, int V)>>();
            var sliceMs = new List<double>(); var sliceKb = new List<double>();
            for (var run = 0; run < 5; run++)
            {
                var vm = await NewVmAsync();
                var view = new SettingsView { DataContext = vm };
                var window = new Window { Width = 1200, Height = 800, Content = view, RequestedThemeVariant = ThemeVariant.Dark };
                window.Show();
                Settle(window);
                var slices = 0;
                while (view.RunWarmSliceForTests() && slices < 5000) slices++;
                Settle(window);
                if (run > 0)
                {
                    foreach (var s in view.WarmSlicesForTests.OrderByDescending(s => s.Bytes).Take(4))
                        _report.Add($"  run {run} big slice: {s.Ms:F1} ms {s.Bytes / 1024} KB gc {s.GcPauseMs:F1} ms {s.Tab} / {s.Step}");
                    foreach (var s in view.WarmSlicesForTests.OrderByDescending(s => s.Ms).Take(3))
                        _report.Add($"  run {run} long slice: {s.Ms:F1} ms {s.Bytes / 1024} KB gc {s.GcPauseMs:F1} ms {s.Tab} / {s.Step}");
                    sliceMs.AddRange(view.WarmSlicesForTests.Select(s => s.Ms));
                    sliceKb.AddRange(view.WarmSlicesForTests.Select(s => s.Bytes / 1024.0));
                }
                view.WarmSlicesForTests.Clear();
                foreach (var (tab, _) in SettingsView.TabPanels)
                {
                    if (tab == SettingsViewModel.TabGeneral) continue;
                    var before = view.GetVisualDescendants().Count();
                    var c = new Cost();
                    vm.SelectedSettingsTab = tab;
                    Settle(window);
                    var (ms, kb) = c.Stop();
                    if (run > 0)
                    {
                        if (!visits.TryGetValue(tab, out var l)) visits[tab] = l = new();
                        l.Add((ms, kb, view.GetVisualDescendants().Count() - before));
                    }
                    Pump(30);
                }
                window.Close();
            }
            _report.Add($"warm slices: ms {Stat(sliceMs)}; KB {Stat(sliceKb)}; slices per view {sliceMs.Count / 4}");
            foreach (var (tab, l) in visits)
                _report.Add($"{tab,-22} first after warm-up: {Median(l.Select(x => x.Ms).ToList()),7:F1} ms {Median(l.Select(x => x.Kb).ToList()),8:F0} KB +{l[0].V,5} visuals");
        }
        finally
        {
            SettingsView.WarmUpEnabled = keep;
            SettingsView.RecordWarmSlices = false;
        }
        Write();
    }

    [AvaloniaFact]
    public async Task Probe_SearchScrollLanguage()
    {
        if (OutFile is null) return;
        EnsureAppStyles();
        var keep = SettingsView.WarmUpEnabled;
        SettingsView.WarmUpEnabled = false;
        try
        {
            _report.Add($"── {DateTime.Now:HH:mm:ss} search / scroll / language ──");
            var vm = await NewVmAsync();
            var view = new SettingsView { DataContext = vm };
            var window = new Window { Width = 1200, Height = 800, Content = view, RequestedThemeVariant = ThemeVariant.Dark };
            window.Show();
            Settle(window);
            Pump(50);

            // First keystroke: realises every page and builds the index.
            var c = new Cost();
            view.SettingsSearchBox.Text = "b";
            var (ims, ikb) = c.Stop();
            c = new Cost();
            Settle(window);
            var (ilms, ilkb) = c.Stop();
            _report.Add($"first keystroke: ApplySearch {ims:F1} ms {ikb:F0} KB; then layout {ilms:F1} ms {ilkb:F0} KB; index entries {view.SearchIndexForTests!.Entries.Count}");
            view.SettingsSearchBox.Text = "";
            Settle(window);

            var applyMs = new List<double>(); var applyKb = new List<double>();
            var layMs = new List<double>();
            var clearMs = new List<double>(); var clearKb = new List<double>();
            const string query = "background colour";
            for (var round = 0; round < 4; round++)
            {
                for (var n = 1; n <= query.Length; n++)
                {
                    c = new Cost();
                    view.SettingsSearchBox.Text = query[..n];
                    var (ms, kb) = c.Stop();
                    c = new Cost();
                    Settle(window);
                    var (lms, _) = c.Stop();
                    if (round > 0) { applyMs.Add(ms); applyKb.Add(kb); layMs.Add(lms); }
                }
                c = new Cost();
                view.SettingsSearchBox.Text = "";
                var (cms, ckb) = c.Stop();
                Settle(window);
                if (round > 0) { clearMs.Add(cms); clearKb.Add(ckb); }
            }
            _report.Add($"keystroke ApplySearch ms {Stat(applyMs)}; KB {Stat(applyKb)}; layout after ms {Stat(layMs)}");
            _report.Add($"clear ApplySearch ms {Stat(clearMs)}; KB {Stat(clearKb)}");

            // Scrolling long pages.
            foreach (var tab in new[] { SettingsViewModel.TabAppearance, SettingsViewModel.TabPlayer, SettingsViewModel.TabLibrary })
            {
                vm.SelectedSettingsTab = tab;
                Settle(window);
                Pump(50);
                var sv = view.SettingsScrollViewer;
                var steps = new List<double>(); var stepKb = new List<double>();
                for (var y = 0.0; y < Math.Min(sv.Extent.Height - sv.Viewport.Height, 3000); y += 48)
                {
                    c = new Cost();
                    sv.Offset = new Vector(0, y);
                    Settle(window);
                    AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                    var (ms, kb) = c.Stop();
                    steps.Add(ms); stepKb.Add(kb);
                }
                _report.Add($"{tab}: extent {sv.Extent.Height:F0} px, scroll step 48 px ms {Stat(steps)}; KB {Stat(stepKb)}");
            }

            // Language switch while open, on a page with many rows (all pages realised by the search).
            vm.SelectedSettingsTab = SettingsViewModel.TabAppearance;
            Settle(window);
            var langMs = new List<double>(); var langKb = new List<double>();
            try
            {
                for (var i = 0; i < 4; i++)
                {
                    foreach (var code in new[] { "de", "en" })
                    {
                        c = new Cost();
                        Noctis.Localization.Loc.Instance.SetCulture(code);
                        Settle(window);
                        var (ms, kb) = c.Stop();
                        if (i > 0) { langMs.Add(ms); langKb.Add(kb); }
                    }
                }
            }
            finally { Noctis.Localization.Loc.Instance.SetCulture("en"); }
            _report.Add($"language switch (all pages built) ms {Stat(langMs)}; KB {Stat(langKb)}");
            window.Close();
        }
        finally { SettingsView.WarmUpEnabled = keep; }
        Write();
    }

    private sealed class CountingPersistence : TestPersistenceService
    {
        public int Saves;
        public override Task SaveSettingsAsync(AppSettings settings) { Interlocked.Increment(ref Saves); return Task.CompletedTask; }
    }

    private static readonly string[] Risky =
    {
        "Developer", "Discord", "LastFm", "ListenBrainz", "Server", "Sync", "Update", "Tidal", "Scrobbl", "Media",
        "Computer", "Plugin", "Download", "Video", "Pairing", "Account", "Guest", "Remote", "Api", "Busy", "Is",
        "Exclusive", "Scan", "Watch", "Startup", "Tray", "Language", "Theme", "Folder",
    };

    /// <summary>Notifications and saves per switch flip and per slider drag (20 ticks).</summary>
    [AvaloniaFact]
    public async Task Probe_NotificationsAndSaves()
    {
        if (OutFile is null) return;
        _report.Add($"── {DateTime.Now:HH:mm:ss} notifications per switch flip / saves per drag ──");
        var persistence = new CountingPersistence();
        var vm = new SettingsViewModel(persistence, new FakeLibraryService(), new NullHistory());
        await vm.LoadAsync();
        var counts = new List<(string Name, int Events, int Distinct)>();
        var props = typeof(SettingsViewModel).GetProperties()
            .Where(p => p.CanWrite && p.GetSetMethod() is not null && p.GetIndexParameters().Length == 0
                        && (p.PropertyType == typeof(bool) || p.PropertyType == typeof(double))
                        && !Risky.Any(r => p.Name.Contains(r)))
            .ToList();
        foreach (var p in props)
        {
            var names = new List<string?>();
            void On(object? s, System.ComponentModel.PropertyChangedEventArgs e) => names.Add(e.PropertyName);
            var old = p.GetValue(vm)!;
            vm.PropertyChanged += On;
            try
            {
                p.SetValue(vm, p.PropertyType == typeof(bool) ? !(bool)old : (double)old + 0.5);
            }
            catch { }
            vm.PropertyChanged -= On;
            try { p.SetValue(vm, old); } catch { }
            counts.Add((p.Name, names.Count, names.Distinct().Count()));
        }
        foreach (var (name, events, distinct) in counts.OrderByDescending(c => c.Events).Take(15))
            _report.Add($"  {name}: {events} PropertyChanged ({distinct} distinct)");
        _report.Add($"  {counts.Count} switches/sliders flipped; median {Median(counts.Select(c => (double)c.Events).ToList())} events");

        // One view model, every flip and back in turn: saves landing between flips.
        {
            var cp = new CountingPersistence();
            var one = new SettingsViewModel(cp, new FakeLibraryService(), new NullHistory());
            await one.LoadAsync();
            await Task.Delay(400);
            Dispatcher.UIThread.RunJobs();
            foreach (var p in props)
            {
                cp.Saves = 0;
                var old = p.GetValue(one)!;
                try { p.SetValue(one, p.PropertyType == typeof(bool) ? !(bool)old : (double)old + 0.5); } catch { }
                try { p.SetValue(one, old); } catch { }
                var sw = Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < 400) { Dispatcher.UIThread.RunJobs(); await Task.Delay(10); }
                if (cp.Saves > 1) _report.Add($"  same-vm flip+back {p.Name}: {cp.Saves} saves in 400 ms");
            }
        }
        if (Environment.GetEnvironmentVariable("NOCTIS_PERF_SKIP_FRESH") == "1") { Write(); return; }

        // Saves per single flip (fresh view model each): anything over one is a save storm.
        foreach (var p in props)
        {
            var cp = new CountingPersistence();
            var fresh = new SettingsViewModel(cp, new FakeLibraryService(), new NullHistory());
            await fresh.LoadAsync();
            await Task.Delay(300);
            Dispatcher.UIThread.RunJobs();
            cp.Saves = 0;
            var old = p.GetValue(fresh)!;
            try { p.SetValue(fresh, p.PropertyType == typeof(bool) ? !(bool)old : (double)old + 0.5); } catch { }
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 700) { Dispatcher.UIThread.RunJobs(); await Task.Delay(10); }
            if (cp.Saves > 1) _report.Add($"  flip {p.Name}: {cp.Saves} saves in 700 ms");
        }

        // A slider drag: 20 ticks 10 ms apart, then the debounce.
        await Task.Delay(600);
        Dispatcher.UIThread.RunJobs();
        foreach (var p in props.Where(p => p.PropertyType == typeof(double)).Take(5))
        {
            persistence.Saves = 0;
            var v = (double)p.GetValue(vm)!;
            for (var i = 0; i < 20; i++)
            {
                try { p.SetValue(vm, v + i * 0.01); } catch { }
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(10);
            }
            await Task.Delay(600);
            Dispatcher.UIThread.RunJobs();
            _report.Add($"  drag {p.Name}: {persistence.Saves} saves for 20 ticks");
        }
        Write();
    }

    private sealed class NullHistory : IPlayHistoryService
    {
        public IReadOnlyList<PlayHistoryEvent> Events { get; } = new List<PlayHistoryEvent>();
        public Task PreloadAsync() => Task.CompletedTask;
        public void RecordPlay(Track track) { }
        public void RecordSkip(Track track) { }
        public Task FlushAsync() => Task.CompletedTask;
    }
}

using System.Diagnostics;
using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.ViewModels;

namespace Noctis.Helpers;

/// <summary>
/// Diagnostic, off unless NOCTIS_SCROLL_BENCH holds a plan: drives a scripted wheel scroll (25
/// notches down and up, 40 ms apart, three times) through the path a real wheel takes (on Windows a
/// WM_MOUSEWHEEL posted to the window at the middle of the target ScrollViewer, so the hit test,
/// pointer-over and SmoothScrollBehavior's tunnel handler all run; elsewhere the routed event is
/// raised there) and measures both threads while the content moves: the UI thread's animation
/// frames, and on the render thread the frames actually drawn (two custom draw ops bracket the
/// whole scene: the first and the last thing the window draws) with their draw time and dirty area.
/// Only frames in which the offset moved count, so a short page that sits at its end for part of
/// the pattern is not read as slow. One CSV line per scroll run goes to NOCTIS_SCROLL_BENCH_OUT,
/// per-frame data to raw-LABEL.csv beside it, both written between runs. Nothing is created and
/// nothing runs when the variable is not set.
///
/// Plan: steps separated by ';' — wait:MS, nav:KEY (sidebar key, e.g. albums), settings:TAB
/// (opens the sheet on that tab), close, glass:on|off, theme:NAME, play (silent: volume 0 and
/// muted first; NOCTIS_SCROLL_BENCH_TRACK names the file), pause, cycles:N, wheel:posted|routed,
/// gpusync:on|off (the closing op waits for the GPU, so the draw time includes its work),
/// warmlog / warmdump:NAME (Settings page warm-up slices), scroll:LABEL, idle:LABEL[@MS] (CPU,
/// private bytes, allocations and retakes while nobody touches the app), artist:NAME (opens the
/// artist's page), lyrics (opens the lyrics page), mask:line|host|off (its edge fade), hero:LABEL[@MS] (the artist page's video: frames shown, the longest wait
/// between two, times it left the screen, its clip and decode size, with CPU and private bytes),
/// quit.
/// </summary>
internal static class ScrollBench
{
    private const int Notches = 25, NotchMs = 40;
    private static int Cycles = 3;
    private static string? RawDir;

    public static void StartIfAsked(Window window)
    {
        var plan = Environment.GetEnvironmentVariable("NOCTIS_SCROLL_BENCH");
        if (string.IsNullOrWhiteSpace(plan)) return;
        var outPath = Environment.GetEnvironmentVariable("NOCTIS_SCROLL_BENCH_OUT");
        if (string.IsNullOrWhiteSpace(outPath)) outPath = Path.Combine(Path.GetTempPath(), "noctis_scrollbench.csv");
        RawDir = Path.GetDirectoryName(Path.GetFullPath(outPath));
        _ = RunAsync(window, plan, outPath);
    }

    private static async Task RunAsync(Window window, string plan, string outPath)
    {
        StreamWriter? output = null;
        try
        {
            output = new StreamWriter(outPath, append: false, Encoding.UTF8) { AutoFlush = true };
            output.WriteLine("label,glass,playing,ui_moving_frames,moving_s,ui_fps,ui_p50,ui_p95,ui_p99,ui_max,ui_over8,ui_over17,"
                             + "rt_frames,rt_fps,draw_p50,draw_p95,draw_max,dirty_avg_pct,gc0,gc1,gc2,gc_pause_ms,offset_travel,standin,retakes");
            var brackets = Bracket.Install(window);
            var vm = window.DataContext as MainWindowViewModel;
            foreach (var raw in plan.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var colon = raw.IndexOf(':');
                var verb = colon < 0 ? raw : raw[..colon];
                var arg = colon < 0 ? "" : raw[(colon + 1)..];
                switch (verb)
                {
                    case "wait":
                        await Task.Delay(int.Parse(arg, CultureInfo.InvariantCulture));
                        break;
                    case "nav":
                        if (vm is not null && vm.IsSettingsModalOpen) vm.CloseSettingsCommand.Execute(null);
                        vm?.NavigateCommand.Execute(arg);
                        await Task.Delay(1500);
                        break;
                    case "settings":
                        if (vm is null) break;
                        if (!vm.IsSettingsModalOpen) vm.OpenSettingsCommand.Execute(null);
                        vm.Settings.SelectSettingsTabCommand.Execute(arg);
                        await Task.Delay(1500);
                        break;
                    case "close":
                        vm?.CloseSettingsCommand.Execute(null);
                        await Task.Delay(800);
                        break;
                    case "glass":
                        if (vm is not null) vm.Settings.LiquidGlassEnabled = arg == "on";
                        await Task.Delay(1500);
                        break;
                    case "play":
                        // Silent only: volume 0 and muted, checked before playing.
                        if (vm is null) break;
                        vm.Player.Volume = 0;
                        vm.Player.IsMuted = true;
                        if (vm.Player.Volume != 0 || !vm.Player.IsMuted) { output.WriteLine("play,refused-not-silent"); break; }
                        if (!vm.Player.IsPlaying)
                        {
                            var lib = App.Services?.GetService(typeof(Noctis.Services.ILibraryService)) as Noctis.Services.ILibraryService;
                            // NOCTIS_SCROLL_BENCH_TRACK: a file of silence to play (the library's own files may be missing).
                            var benchFile = Environment.GetEnvironmentVariable("NOCTIS_SCROLL_BENCH_TRACK");
                            var track = !string.IsNullOrEmpty(benchFile) && File.Exists(benchFile)
                                ? new Noctis.Models.Track { FilePath = benchFile, Title = "Bench", Artist = "Bench", Album = "Bench", Duration = TimeSpan.FromMinutes(10) }
                                : vm.Player.CurrentTrack ?? lib?.Tracks.FirstOrDefault(t => File.Exists(t.FilePath));
                            if (track is not null) vm.Player.PlayFrom(track, TimeSpan.FromSeconds(30));
                        }
                        await Task.Delay(2500);
                        break;
                    case "pause":
                        if (vm?.Player.IsPlaying == true) vm.Player.PlayPauseCommand.Execute(null);
                        await Task.Delay(500);
                        break;
                    case "theme":
                        if (vm is null) break;
                        switch (arg)
                        {
                            case "Gray": vm.Settings.SetGrayThemeCommand.Execute(null); break;
                            case "Dark": vm.Settings.SetDarkThemeCommand.Execute(null); break;
                            case "Light": vm.Settings.SetLightThemeCommand.Execute(null); break;
                            case "Midnight": vm.Settings.SetMidnightThemeCommand.Execute(null); break;
                            case "Ink": vm.Settings.SetInkThemeCommand.Execute(null); break;
                            case "Smoke": vm.Settings.SetSmokeThemeCommand.Execute(null); break;
                        }
                        await Task.Delay(1500);
                        break;
                    case "warmlog":
                        Noctis.Views.SettingsView.RecordWarmSlices = true;
                        break;
                    case "warmdump":
                        if (window.GetVisualDescendants().OfType<Noctis.Views.SettingsView>().FirstOrDefault() is { } sview && RawDir is { } wd)
                        {
                            using var w = new StreamWriter(Path.Combine(wd, $"warm-{arg}.csv"), false, Encoding.UTF8);
                            w.WriteLine("ms,bytes,gc_pause_ms,tab,step");
                            foreach (var (ms, bytes, gcp, tab, step) in sview.WarmSlicesForTests)
                                w.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{ms:0.00},{bytes},{gcp:0.00},{tab},{step.Replace(',', ' ')}"));
                        }
                        break;
                    case "cycles":
                        Cycles = int.Parse(arg, CultureInfo.InvariantCulture);
                        break;
                    case "wheel":
                        Posted = arg == "posted" && OperatingSystem.IsWindows();
                        break;
                    case "gpusync":
                        Bracket.GpuSync = arg == "on";
                        break;
                    case "scroll":
                        var line = await ScrollRunAsync(window, vm, brackets, arg);
                        output.WriteLine(line);
                        break;
                    case "behind":
                    case "themelat":
                    {
                        // With the sheet open: change what is under it (navigate the page, or switch the
                        // theme) and time how long until the stand-in shows a new frame.
                        var scrim = window.FindControl<Noctis.Controls.BlurredBackdrop>("SettingsScrim");
                        var before = scrim?.RetakeCount ?? 0;
                        var t0 = Stopwatch.GetTimestamp();
                        if (verb == "behind") vm?.NavigateCommand.Execute(arg);
                        else if (vm is not null)
                        {
                            if (arg == "Ink") vm.Settings.SetInkThemeCommand.Execute(null);
                            else if (arg == "Dark") vm.Settings.SetDarkThemeCommand.Execute(null);
                            else vm.Settings.SetGrayThemeCommand.Execute(null);
                        }
                        while ((scrim?.RetakeCount ?? before + 1) == before && Stopwatch.GetElapsedTime(t0).TotalMilliseconds < 3000)
                            await Task.Delay(5);
                        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                            $"{verb},{arg},retake_after_ms={Stopwatch.GetElapsedTime(t0).TotalMilliseconds:0},retaken={(scrim?.RetakeCount ?? 0) > before}"));
                        await Task.Delay(1500);
                        break;
                    }
                    case "lyrics":
                        vm?.ShowLyricsPage();
                        await Task.Delay(2500);
                        break;
                    case "mask":
                        // The lyrics page's edge fade: per line (the page), one mask over the column
                        // (as it was), or off (attribution of its draw cost).
                        if (window.GetVisualDescendants().OfType<Noctis.Views.LyricsView>().FirstOrDefault() is { } lyricsPage)
                            lyricsPage.EdgeFade = arg switch
                            {
                                "host" => Noctis.Views.LyricsView.EdgeFadeMode.Host,
                                "off" => Noctis.Views.LyricsView.EdgeFadeMode.Off,
                                _ => Noctis.Views.LyricsView.EdgeFadeMode.PerLine,
                            };
                        await Task.Delay(500);
                        break;
                    case "lyricmotion":
                        output.WriteLine(await LyricMotionAsync(window, arg));
                        break;
                    case "idle":
                        output.WriteLine(await IdleRunAsync(window, vm, brackets, arg));
                        break;
                    case "artist":
                        if (vm is not null && vm.IsSettingsModalOpen) vm.CloseSettingsCommand.Execute(null);
                        vm?.OpenArtistByName(arg);
                        await Task.Delay(1500);
                        break;
                    case "album":
                    {
                        // album:NAME opens that album's page (the biggest album, next to a playlist of as many rows).
                        if (vm is not null && vm.IsSettingsModalOpen) vm.CloseSettingsCommand.Execute(null);
                        var lib = App.Services?.GetService(typeof(Noctis.Services.ILibraryService)) as Noctis.Services.ILibraryService;
                        if (lib?.Albums.FirstOrDefault(a => a.Name == arg) is { } album) vm?.OpenAlbumDetail(album);
                        await Task.Delay(1500);
                        break;
                    }
                    case "hero":
                        output.WriteLine(await HeroRunAsync(window, arg));
                        break;
                    case "quit":
                        if (vm?.Player.IsPlaying == true) vm.Player.PlayPauseCommand.Execute(null);
                        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime life)
                            life.Shutdown();
                        return;
                }
            }
        }
        catch (Exception ex)
        {
            try { output?.WriteLine("error," + ex.GetType().Name + "," + ex.Message.Replace(',', ' ')); } catch { }
        }
        finally
        {
            output?.Dispose();
        }
    }

    /// <summary>The ScrollViewer the wheel goes to: the Settings page while the sheet is up, else the
    /// largest visible scrollable one in the app content.</summary>
    private static ScrollViewer? FindTarget(Window window, MainWindowViewModel? vm)
    {
        if (vm is { IsSettingsModalOpen: true })
            return window.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault(s => s.Name == "SettingsScrollViewer");
        return window.GetVisualDescendants().OfType<ScrollViewer>()
            .Where(s => s.IsEffectivelyVisible && s.Extent.Height > s.Viewport.Height + 1 && SmoothScrollBehavior.GetIsEnabled(s))
            .OrderByDescending(s => s.Viewport.Width * s.Viewport.Height)
            .FirstOrDefault();
    }

    private static async Task<string> ScrollRunAsync(Window window, MainWindowViewModel? vm, Bracket brackets, string label)
    {
        var sv = FindTarget(window, vm);
        if (sv is null) return $"{label},no-target";
        // Start from the top so every run covers the same content.
        sv.Offset = new Vector(sv.Offset.X, 0);
        await Task.Delay(600);

        var ui = new List<(long T, double Y)>(4096);
        var running = true;
        void OnFrame(TimeSpan _)
        {
            ui.Add((Stopwatch.GetTimestamp(), sv.Offset.Y));
            if (running) window.RequestAnimationFrame(OnFrame);
        }
        window.RequestAnimationFrame(OnFrame);

        var gc0 = GC.CollectionCount(0); var gc1 = GC.CollectionCount(1); var gc2 = GC.CollectionCount(2);
        var pause = GC.GetTotalPauseDuration();
        var scrim = window.FindControl<Noctis.Controls.BlurredBackdrop>("SettingsScrim");
        var retakes = scrim?.RetakeCount ?? 0;
        brackets.Begin();
        var pointer = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true);
        for (var c = 0; c < Cycles; c++)
        {
            foreach (var dir in new[] { -1, 1 })
            {
                for (var i = 0; i < Notches; i++)
                {
                    RaiseNotch(window, sv, pointer, dir);
                    await Task.Delay(NotchMs);
                }
                await Task.Delay(500);
            }
        }
        await Task.Delay(300);
        running = false;
        var rt = brackets.End();
        var gcPause = (GC.GetTotalPauseDuration() - pause).TotalMilliseconds;

        // Moving windows: consecutive UI frames whose offset differs.
        var moving = new List<(long From, long To)>();
        var uiIntervals = new List<double>();
        double travel = 0;
        for (var i = 1; i < ui.Count; i++)
        {
            var dy = Math.Abs(ui[i].Y - ui[i - 1].Y);
            if (dy < 0.01) continue;
            travel += dy;
            var ms = Stopwatch.GetElapsedTime(ui[i - 1].T, ui[i].T).TotalMilliseconds;
            uiIntervals.Add(ms);
            moving.Add((ui[i - 1].T, ui[i].T));
        }
        bool InMoving(long t)
        {
            foreach (var (from, to) in moving) if (t > from && t <= to) return true;
            return false;
        }
        var movingSeconds = uiIntervals.Sum() / 1000.0;
        var draw = new List<double>();
        var dirty = new List<double>();
        var rtFrames = 0;
        foreach (var f in rt)
        {
            if (!InMoving(f.Start)) continue;
            rtFrames++;
            draw.Add(Stopwatch.GetElapsedTime(f.Start, f.End).TotalMilliseconds);
            dirty.Add(f.DirtyFraction);
        }
        if (RawDir is { } rawDir)
        {
            try
            {
                using var raw = new StreamWriter(Path.Combine(rawDir, $"raw-{label}.csv"), false, Encoding.UTF8);
                var t0 = ui.Count > 0 ? ui[0].T : 0;
                double Ms(long t) => (t - t0) * 1000.0 / Stopwatch.Frequency;
                raw.WriteLine("kind,t_ms,a,b,c,d,e");
                foreach (var (t, y) in ui) raw.WriteLine(string.Create(CultureInfo.InvariantCulture, $"ui,{Ms(t):0.000},{y:0.00},,,,"));
                foreach (var f in rt)
                    raw.WriteLine(string.Create(CultureInfo.InvariantCulture,
                        $"rt,{Ms(f.Start):0.000},{Ms(f.End):0.000},{f.Clip.Left} {f.Clip.Top} {f.Clip.Right} {f.Clip.Bottom},{f.Whole.Left:0} {f.Whole.Top:0} {f.Whole.Right:0} {f.Whole.Bottom:0},,"));
            }
            catch (IOException) { }
        }
        uiIntervals.Sort();
        draw.Sort();
        static double P(List<double> v, double p) => v.Count == 0 ? double.NaN : v[Math.Min(v.Count - 1, (int)(v.Count * p))];
        var inv = CultureInfo.InvariantCulture;
        var glass = vm?.Settings.LiquidGlassEnabled == true ? "on" : "off";
        var playing = vm?.Player.IsPlaying == true ? "yes" : "no";
        return string.Create(inv,
            $"{label},{glass},{playing},{uiIntervals.Count},{movingSeconds:0.00},{(movingSeconds > 0 ? uiIntervals.Count / movingSeconds : 0):0.0},"
            + $"{P(uiIntervals, .5):0.00},{P(uiIntervals, .95):0.00},{P(uiIntervals, .99):0.00},{(uiIntervals.Count > 0 ? uiIntervals[^1] : 0):0.00},"
            + $"{uiIntervals.Count(x => x > 8)},{uiIntervals.Count(x => x > 17)},"
            + $"{rtFrames},{(movingSeconds > 0 ? rtFrames / movingSeconds : 0):0.0},{P(draw, .5):0.00},{P(draw, .95):0.00},{(draw.Count > 0 ? draw[^1] : 0):0.00},"
            + $"{(dirty.Count > 0 ? dirty.Average() * 100 : 0):0.0},{GC.CollectionCount(0) - gc0},{GC.CollectionCount(1) - gc1},{GC.CollectionCount(2) - gc2},{gcPause:0.0},{travel:0},{scrim?.IsStandingIn == true},{(scrim?.RetakeCount ?? 0) - retakes}");
    }

    /// <summary>Routed (raise the event on the element) or posted (a WM_MOUSEWHEEL to the window, the
    /// real input path: hit test, pointer-over at the wheel's point, then the same routed event).</summary>
    private static bool Posted = OperatingSystem.IsWindows();

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool PostMessageW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    /// <summary>idle:LABEL[@MS] — nobody touches the app for MS (default 12000): process CPU, private
    /// bytes (sampled every 500 ms), managed bytes allocated, collections and stand-in retakes.</summary>
    private static async Task<string> IdleRunAsync(Window window, MainWindowViewModel? vm, Bracket brackets, string arg)
    {
        var at = arg.IndexOf('@');
        var label = at < 0 ? arg : arg[..at];
        var ms = at < 0 ? 12000 : int.Parse(arg[(at + 1)..], CultureInfo.InvariantCulture);
        var scrim = window.FindControl<Noctis.Controls.BlurredBackdrop>("SettingsScrim");
        using var proc = Process.GetCurrentProcess();
        var retakes = scrim?.RetakeCount ?? 0;
        var gc0 = GC.CollectionCount(0); var gc1 = GC.CollectionCount(1); var gc2 = GC.CollectionCount(2);
        var alloc = GC.GetTotalAllocatedBytes(precise: false);
        proc.Refresh();
        var cpu = proc.TotalProcessorTime;
        var privStart = proc.PrivateMemorySize64;
        var privMax = privStart;
        brackets.Begin();
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms)
        {
            await Task.Delay(500);
            proc.Refresh();
            privMax = Math.Max(privMax, proc.PrivateMemorySize64);
        }
        var frames = brackets.End();
        proc.Refresh();
        var cpuPct = (proc.TotalProcessorTime - cpu).TotalMilliseconds / sw.Elapsed.TotalMilliseconds * 100;
        // Render-thread frames drawn meanwhile and the device pixels they repainted.
        double dirtyPx = 0;
        foreach (var f in frames) dirtyPx += (double)f.Clip.Width * f.Clip.Height;
        if (RawDir is { } rawDir)
        {
            try
            {
                using var raw = new StreamWriter(Path.Combine(rawDir, $"raw-idle-{label}.csv"), false, Encoding.UTF8);
                raw.WriteLine("t_ms,draw_ms,clip");
                var t0 = frames.Count > 0 ? frames[0].Start : 0;
                foreach (var f in frames)
                    raw.WriteLine(string.Create(CultureInfo.InvariantCulture,
                        $"{(f.Start - t0) * 1000.0 / Stopwatch.Frequency:0.0},{Stopwatch.GetElapsedTime(f.Start, f.End).TotalMilliseconds:0.000},{f.Clip.Left} {f.Clip.Top} {f.Clip.Right} {f.Clip.Bottom}"));
            }
            catch (IOException) { }
        }
        var n = (scrim?.RetakeCount ?? 0) - retakes;
        var allocMb = (GC.GetTotalAllocatedBytes(precise: false) - alloc) / 1048576.0;
        var glass = vm?.Settings.LiquidGlassEnabled == true ? "on" : "off";
        var playing = vm?.Player.IsPlaying == true ? "yes" : "no";
        return string.Create(CultureInfo.InvariantCulture,
            $"idle,{label},{glass},{playing},cpu_pct={cpuPct:0.0},priv_start_mb={privStart / 1048576.0:0},priv_end_mb={proc.PrivateMemorySize64 / 1048576.0:0},priv_max_mb={privMax / 1048576.0:0},"
            + $"alloc_mb={allocMb:0.0},gc={GC.CollectionCount(0) - gc0}/{GC.CollectionCount(1) - gc1}/{GC.CollectionCount(2) - gc2},retakes={n},alloc_per_retake_kb={(n > 0 ? allocMb * 1024 / n : 0):0},"
            + $"rt_frames_per_s={frames.Count / sw.Elapsed.TotalSeconds:0.0},dirty_mpx_per_s={dirtyPx / 1e6 / sw.Elapsed.TotalSeconds:0.00}");
    }

    /// <summary>hero:LABEL[@MS]: the artist page's video over a window long enough to hold a loop
    /// (the clips run 10-25 s): frames shown a second, the longest gap between two new frames
    /// (a seam at the loop point shows here), how often its frame went away (a flash), and the
    /// process CPU and private bytes meanwhile.</summary>
    private static async Task<string> HeroRunAsync(Window window, string arg)
    {
        var at = arg.IndexOf('@');
        var label = at < 0 ? arg : arg[..at];
        var ms = at < 0 ? 30000 : int.Parse(arg[(at + 1)..], CultureInfo.InvariantCulture);
        var hero = window.GetVisualDescendants().OfType<Noctis.Controls.VideoBackdrop>().FirstOrDefault(v => v.Name == "HeroVideo");
        if (hero is null) return $"hero,{label},no hero";
        using var proc = Process.GetCurrentProcess();
        proc.Refresh();
        var cpu = proc.TotalProcessorTime;
        var privStart = proc.PrivateMemorySize64;
        var privMax = privStart;
        var frames0 = hero.FramesPresented;
        var lastCount = frames0;
        var lastChange = Stopwatch.GetTimestamp();
        double longestGap = 0;
        var frameLost = 0;
        var hadFrame = hero.HasFrame;
        var sw = Stopwatch.StartNew();
        var done = new TaskCompletionSource();
        void OnFrame(TimeSpan _)
        {
            var now = Stopwatch.GetTimestamp();
            if (hero.FramesPresented != lastCount)
            {
                if (lastCount != frames0) longestGap = Math.Max(longestGap, Stopwatch.GetElapsedTime(lastChange, now).TotalMilliseconds);
                lastCount = hero.FramesPresented;
                lastChange = now;
            }
            if (hadFrame && !hero.HasFrame) frameLost++;
            hadFrame = hero.HasFrame;
            if (sw.ElapsedMilliseconds < ms) window.RequestAnimationFrame(OnFrame);
            else done.TrySetResult();
        }
        window.RequestAnimationFrame(OnFrame);
        while (!done.Task.IsCompleted)
        {
            await Task.WhenAny(done.Task, Task.Delay(500));
            proc.Refresh();
            privMax = Math.Max(privMax, proc.PrivateMemorySize64);
        }
        proc.Refresh();
        var seconds = sw.Elapsed.TotalSeconds;
        var cpuPct = (proc.TotalProcessorTime - cpu).TotalMilliseconds / sw.Elapsed.TotalMilliseconds * 100;
        return string.Create(CultureInfo.InvariantCulture,
            $"hero,{label},clip={hero.ClipPixelSize.Width}x{hero.ClipPixelSize.Height},decode_cap={hero.MaxDecodeSide},paused={hero.IsPaused},"
            + $"fps={(hero.FramesPresented - frames0) / seconds:0.0},longest_gap_ms={longestGap:0},frame_lost={frameLost},"
            + $"cpu_pct={cpuPct:0.0},priv_start_mb={privStart / 1048576.0:0},priv_end_mb={proc.PrivateMemorySize64 / 1048576.0:0},priv_max_mb={privMax / 1048576.0:0}");
    }

    /// <summary>
    /// lyricmotion:LABEL[@MS] — how far the lyric lines move between stand-in frames: samples the
    /// lyrics scroller's offset every UI frame, and for each candidate retake rate the largest step
    /// a frame at that rate would show, in device px and in stand-in px (the stand-in renders at
    /// StandInPixelsPerSigma px per blur sigma, so a step under one stand-in px cannot show).
    /// </summary>
    private static async Task<string> LyricMotionAsync(Window window, string arg)
    {
        var at = arg.IndexOf('@');
        var label = at < 0 ? arg : arg[..at];
        var ms = at < 0 ? 12000 : int.Parse(arg[(at + 1)..], CultureInfo.InvariantCulture);
        var sv = window.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault(v => v.Name == "LyricsScrollViewer");
        if (sv is null) return $"lyricmotion,{label},no-scroller";
        var scale = window.RenderScaling;
        var sigma = (0.288675 * Noctis.Controls.BlurredBackdrop.LiveRadiusFor(Noctis.Controls.BackdropSnapshot.BlurRadius) + 0.5) * scale;
        var fraction = Math.Clamp(Noctis.Controls.BlurredBackdrop.StandInPixelsPerSigma / sigma, Noctis.Controls.BlurredBackdrop.MinStandInScale, 1);
        var standInPx = 1 / fraction; // device px per stand-in px
        var samples = new List<(long T, double Y)>(4096);
        var running = true;
        void OnFrame(TimeSpan _)
        {
            samples.Add((Stopwatch.GetTimestamp(), sv.Offset.Y * scale));
            if (running) window.RequestAnimationFrame(OnFrame);
        }
        window.RequestAnimationFrame(OnFrame);
        await Task.Delay(ms);
        running = false;
        var sb = new StringBuilder(string.Create(CultureInfo.InvariantCulture,
            $"lyricmotion,{label},sigma_dev={sigma:0.0},standin_px={standInPx:0.00}"));
        double maxSpeed = 0;
        for (var i = 1; i < samples.Count; i++)
        {
            var dt = Stopwatch.GetElapsedTime(samples[i - 1].T, samples[i].T).TotalSeconds;
            if (dt > 0) maxSpeed = Math.Max(maxSpeed, Math.Abs(samples[i].Y - samples[i - 1].Y) / dt);
        }
        sb.Append(string.Create(CultureInfo.InvariantCulture, $",max_speed_dev_px_s={maxSpeed:0}"));
        foreach (var rate in new[] { 30, 20, 15, 10, 5, 2, 1 })
        {
            // Step a stand-in frame at this rate shows: the offset change across each 1/rate window.
            var window_ = (long)(Stopwatch.Frequency / (double)rate);
            double maxStep = 0;
            int steps = 0, visible = 0;
            var j = 0;
            for (var i = 0; i < samples.Count; i++)
            {
                while (j < samples.Count && samples[j].T - samples[i].T < window_) j++;
                if (j >= samples.Count) break;
                var step = Math.Abs(samples[j].Y - samples[i].Y);
                if (step > 0.01) { steps++; if (step >= standInPx) visible++; }
                maxStep = Math.Max(maxStep, step);
            }
            sb.Append(string.Create(CultureInfo.InvariantCulture, $",r{rate}_max_step_dev={maxStep:0.0}/standin={maxStep / standInPx:0.0}/visible_pct={(steps > 0 ? 100.0 * visible / steps : 0):0}"));
        }
        return sb.ToString();
    }

    private static void RaiseNotch(Window window, ScrollViewer sv, IPointer pointer, int direction)
    {
        var center = new Point(sv.Bounds.Width / 2, sv.Bounds.Height / 2);
        if (sv.TranslatePoint(center, window) is not { } at) return;
        if (Posted && window.TryGetPlatformHandle()?.Handle is { } hwnd && hwnd != IntPtr.Zero)
        {
            var screen = window.PointToScreen(at);
            var wParam = (IntPtr)((direction * 120) << 16);
            var lParam = (IntPtr)((screen.Y << 16) | (screen.X & 0xFFFF));
            PostMessageW(hwnd, 0x020A, wParam, lParam);
            return;
        }
        var source = window.InputHitTest(at) as Interactive ?? sv;
        source.RaiseEvent(new PointerWheelEventArgs(
            source, pointer, window, at, (ulong)Environment.TickCount64,
            new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.Other),
            KeyModifiers.None, new Vector(0, direction))
        { RoutedEvent = InputElement.PointerWheelChangedEvent });
    }

    /// <summary>Two full-window controls, the first and the last the window draws, whose draw ops
    /// time each rendered frame on the render thread.</summary>
    private sealed class Bracket
    {
        public static volatile bool GpuSync;
        private readonly Frame[] _frames = new Frame[16384];
        private int _count = -1;
        private long _start;
        private Rect _clip;
        private SkiaSharp.SKRectI _clipRect;
        private SkiaSharp.SKRect _wholeRect;

        public struct Frame
        {
            public long Start, End;
            public double DirtyFraction;
            public SkiaSharp.SKRectI Clip;
            public SkiaSharp.SKRect Whole;
        }

        public static Bracket Install(Window window)
        {
            var b = new Bracket();
            if (window.Content is Panel root)
            {
                root.Children.Insert(0, new Marker(b, first: true));
                root.Children.Add(new Marker(b, first: false) { ZIndex = int.MaxValue });
            }
            return b;
        }

        public void Begin() => Volatile.Write(ref _count, 0);

        public List<Frame> End()
        {
            var n = Interlocked.Exchange(ref _count, -1);
            return _frames.Take(Math.Clamp(n, 0, _frames.Length)).ToList();
        }

        private void OnStart(double dirtyFraction, SkiaSharp.SKRectI clip, SkiaSharp.SKRect whole)
        {
            _clipRect = clip;
            _wholeRect = whole;
            _start = Stopwatch.GetTimestamp();
            _clip = new Rect(0, 0, dirtyFraction, 0);
        }

        private void OnEnd(ImmediateDrawingContext context)
        {
            if (GpuSync && context.TryGetFeature<ISkiaSharpApiLeaseFeature>() is { } feature)
            {
                using var lease = feature.Lease();
                lease.GrContext?.Flush(true, true);
            }
            var end = Stopwatch.GetTimestamp();
            var n = Volatile.Read(ref _count);
            if (n < 0 || n >= _frames.Length || _start == 0) return;
            _frames[n] = new Frame { Start = _start, End = end, DirtyFraction = _clip.Width, Clip = _clipRect, Whole = _wholeRect };
            Volatile.Write(ref _count, n + 1);
            _start = 0;
        }

        private sealed class Marker : Control
        {
            private readonly Bracket _owner;
            private readonly bool _first;
            public Marker(Bracket owner, bool first)
            {
                _owner = owner;
                _first = first;
                IsHitTestVisible = false;
            }

            public override void Render(DrawingContext context) => context.Custom(new Op(new Rect(Bounds.Size), this));

            private sealed class Op(Rect bounds, Marker marker) : ICustomDrawOperation
            {
                public Rect Bounds { get; } = bounds;
                public bool HitTest(Point p) => false;
                public bool Equals(ICustomDrawOperation? other) => other is Op o && o.Bounds == Bounds && ReferenceEquals(o._marker, _marker);
                private readonly Marker _marker = marker;
                public void Dispose() { }
                public void Render(ImmediateDrawingContext context)
                {
                    if (!_marker._first)
                    {
                        _marker._owner.OnEnd(context);
                        return;
                    }
                    var fraction = 1.0;
                    SkiaSharp.SKRectI clipRect = default;
                    SkiaSharp.SKRect wholeRect = default;
                    if (context.TryGetFeature<ISkiaSharpApiLeaseFeature>() is { } feature)
                    {
                        using var lease = feature.Lease();
                        var clip = lease.SkCanvas.DeviceClipBounds;
                        var whole = lease.SkCanvas.TotalMatrix.MapRect(new SkiaSharp.SKRect(0, 0, (float)Bounds.Width, (float)Bounds.Height));
                        var size = (double)whole.Width * whole.Height;
                        fraction = size > 0 ? Math.Min(1, clip.Width * (double)clip.Height / size) : double.NaN;
                        clipRect = clip;
                        wholeRect = whole;
                    }
                    _marker._owner.OnStart(fraction, clipRect, wholeRect);
                }
            }
        }
    }
}

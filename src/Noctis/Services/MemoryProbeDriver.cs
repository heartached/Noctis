using System.Diagnostics;
using System.Globalization;
using System.Text;
using Avalonia.Controls;
using Avalonia.Threading;
using Noctis.ViewModels;

namespace Noctis.Services;

/// <summary>
/// Diagnostic, off unless NOCTIS_DRIVE names a folder: lets a script drive the app without
/// a mouse or keyboard (and without UI Automation, whose peers would themselves add to the
/// memory being measured). Every 250 ms the lines appended to <c>cmd.txt</c> in that folder
/// run on the UI thread, one by one; each writes a line to <c>ack.txt</c>. Commands:
/// <c>nav &lt;key&gt;</c>, <c>album &lt;index&gt;</c>, <c>artist &lt;index&gt;</c>,
/// <c>settings open|close</c>, <c>lyrics</c>, <c>play</c>, <c>pause</c>, <c>next</c>,
/// <c>prev</c>, <c>mini</c> (toggle), <c>volume &lt;0-100&gt;</c>, <c>playlist &lt;file of paths&gt;</c>, <c>stop</c>,
/// <c>set &lt;Settings property&gt; &lt;value&gt;</c>, <c>player &lt;Player property&gt; &lt;value&gt;</c>, <c>window min|restore</c>, <c>snap &lt;label&gt;</c> (memory
/// figures), <c>snapgc &lt;label&gt;</c> (the same after a full blocking collection: what is
/// really retained), <c>native &lt;label&gt;</c> (private memory split into GC, native heaps and
/// the rest, <see cref="NativeMemorySplit"/>), <c>styles &lt;name&gt;</c> (style instances by
/// style into styles-NAME.txt, <see cref="StyleInstanceCensus"/>), <c>propdump &lt;name&gt;</c>
/// (style-set values into props-NAME.txt), <c>search &lt;text&gt;</c> (the top bar search text),
/// <c>settingsrelease</c> (the Settings sheet's after-close release, now), <c>timed &lt;command&gt;</c>
/// (a second ack when the second frame after the command starts),
/// <c>tip &lt;x&gt; &lt;y&gt;</c> (opens the tooltip of the control at that point of the
/// window, in its layout units: a hover a posted mouse move cannot hold), <c>tip off</c>,
/// <c>visuals &lt;x&gt; &lt;y&gt;</c> (every visible visual at that window point, into visuals.txt). Costs one
/// environment read when off.
/// </summary>
internal sealed class MemoryProbeDriver
{
    private readonly Window _window;
    private readonly MainWindowViewModel _vm;
    private readonly ILibraryService _library;
    private readonly string _cmdPath;
    private readonly string _ackPath;
    private readonly object _ackGate = new();
    private int _done;
    private GpuCacheProbe? _gpu;

    private MemoryProbeDriver(Window window, MainWindowViewModel vm, ILibraryService library, string folder)
    {
        _window = window;
        _vm = vm;
        _library = library;
        _cmdPath = Path.Combine(folder, "cmd.txt");
        _ackPath = Path.Combine(folder, "ack.txt");
    }

    public static void StartIfAsked(Window window, MainWindowViewModel vm, ILibraryService library)
    {
        var folder = Environment.GetEnvironmentVariable("NOCTIS_DRIVE");
        if (string.IsNullOrWhiteSpace(folder)) return;
        try
        {
            Directory.CreateDirectory(folder);
            var driver = new MemoryProbeDriver(window, vm, library, folder);
            driver._gpu = GpuCacheProbe.Install(window);
            // Lines already in the file belong to an earlier run.
            driver._done = File.Exists(driver._cmdPath) ? File.ReadAllLines(driver._cmdPath).Length : 0;
            driver.Ack("start", "ok", $"pid={Environment.ProcessId}");
            DispatcherTimer.Run(() =>
            {
                driver.Poll();
                return true;
            }, TimeSpan.FromMilliseconds(250));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A diagnostic that cannot use its folder stays off.
        }
    }

    private void Poll()
    {
        string[] lines;
        try
        {
            if (!File.Exists(_cmdPath)) return;
            using var stream = new FileStream(_cmdPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            lines = reader.ReadToEnd().Split('\n');
        }
        catch (IOException) { return; }

        // The last element is what follows the final newline: only complete lines run.
        for (; _done < lines.Length - 1; _done++)
        {
            var line = lines[_done].Trim();
            if (line.Length == 0) continue;
            var started = Stopwatch.GetTimestamp();
            try
            {
                var result = Run(line);
                // How long the command held the UI thread (a page build, the Settings sheet's first open).
                Ack(line, "ok", $"{Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0}ms {result}");
            }
            catch (Exception ex) { Ack(line, "error", ex.GetType().Name + ": " + ex.Message); }
        }
    }

    private string Run(string line)
    {
        var parts = line.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        var arg = parts.Length > 1 ? parts[1] : "";
        switch (parts[0])
        {
            case "nav":
                _vm.NavigateCommand.Execute(arg);
                return "";
            case "album":
            {
                var albums = _library.Albums;
                var album = albums[int.Parse(arg, CultureInfo.InvariantCulture) % albums.Count];
                _vm.OpenAlbumDetail(album);
                return album.Name;
            }
            case "artist":
            {
                var artists = _library.Artists;
                var artist = artists[int.Parse(arg, CultureInfo.InvariantCulture) % artists.Count];
                _vm.OpenArtistByName(artist.Name);
                return artist.Name;
            }
            case "settings":
                if (arg == "open") _vm.OpenSettingsCommand.Execute(null);
                else _vm.CloseSettingsCommand.Execute(null);
                return "";
            case "settab":
                _vm.Settings.SelectedSettingsTab = arg;
                return _vm.Settings.SelectedSettingsTab;
            case "lyrics":
                _vm.ShowLyricsPage();
                return "";
            case "pickvideo":
                // The song menu's Music Video from YouTube (the dialog), for the playing song.
                _vm.Player.PickMusicVideoCommand.Execute(null);
                return _vm.Player.CanPickMusicVideo ? "opened" : "not available";
            case "spectrogram":
                // The song menu's Tools ▸ Spectrogram, for the playing song.
                if (_vm.Player.CurrentTrack is not { } spectro) return "no track";
                _ = ViewModels.MetadataHelper.OpenSpectrogramWindow(spectro);
                return spectro.Title;
            case "lyricsmode":
                // The island menu's Lyrics Display → Synced / Plain, through the same command.
                if (arg == "plain") _vm.Player.SetLyricsPlainCommand.Execute(null);
                else _vm.Player.SetLyricsSyncedCommand.Execute(null);
                return _vm.Player.IsLyricsPlainActive ? "plain" : "synced";
            case "play":
                if (_vm.Player.State != Models.PlaybackState.Playing) _vm.Player.PlayPauseCommand.Execute(null);
                return _vm.Player.CurrentTrack?.Title ?? "(no track)";
            case "playfrom":
            {
                // Songs found on disk, from the given library index on (the restored queue's may be gone).
                var start = int.Parse(arg, CultureInfo.InvariantCulture);
                var tracks = _library.Tracks.Skip(start).Where(t => File.Exists(t.FilePath)).Take(20).ToList();
                if (tracks.Count == 0) return "(no track on disk)";
                _vm.Player.PlayAll(tracks);
                return tracks[0].Title;
            }
            case "playlist":
            {
                // The library's tracks for the file paths listed in the given text file, in that order.
                var byPath = _library.Tracks
                    .GroupBy(t => t.FilePath, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
                var tracks = File.ReadAllLines(arg)
                    .Select(l => l.Trim())
                    .Where(l => l.Length > 0 && byPath.ContainsKey(l))
                    .Select(l => byPath[l])
                    .ToList();
                if (tracks.Count == 0) return "(no listed track in the library)";
                _vm.Player.PlayAll(tracks);
                return $"{tracks.Count} tracks, first={tracks[0].Title}";
            }
            case "stop":
                _vm.Player.StopPlaybackCommand.Execute(null);
                return _vm.Player.State.ToString();
            case "set":
            {
                // A Settings page property by name (bool, number or text), as if switched there.
                var kv = arg.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
                var prop = _vm.Settings.GetType().GetProperty(kv[0])
                    ?? throw new ArgumentException("no setting " + kv[0]);
                var value = Convert.ChangeType(kv[1], prop.PropertyType, CultureInfo.InvariantCulture);
                prop.SetValue(_vm.Settings, value);
                return Convert.ToString(prop.GetValue(_vm.Settings), CultureInfo.InvariantCulture) ?? "";
            }
            case "player":
            {
                // A player property by name (bool, number or text), e.g. "player IsWatchingMusicVideo True".
                var kv = arg.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
                var prop = _vm.Player.GetType().GetProperty(kv[0])
                    ?? throw new ArgumentException("no player property " + kv[0]);
                prop.SetValue(_vm.Player, Convert.ChangeType(kv[1], prop.PropertyType, CultureInfo.InvariantCulture));
                return Convert.ToString(prop.GetValue(_vm.Player), CultureInfo.InvariantCulture) ?? "";
            }
            case "pause":
                if (_vm.Player.State == Models.PlaybackState.Playing) _vm.Player.PlayPauseCommand.Execute(null);
                return _vm.Player.State.ToString();
            case "next":
                _vm.Player.NextCommand.Execute(null);
                return _vm.Player.CurrentTrack?.Title ?? "(no track)";
            case "prev":
                _vm.Player.PreviousCommand.Execute(null);
                return _vm.Player.CurrentTrack?.Title ?? "(no track)";
            case "mini":
                // Opens or closes the mini player as its shortcut does.
                if (_window is Views.MainWindow main) main.ToggleMiniPlayer();
                return "";
            case "state":
                return $"{_vm.Player.State} volume={_vm.Player.Volume} track={_vm.Player.CurrentTrack?.Title}";
            case "volume":
                _vm.Player.Volume = int.Parse(arg, CultureInfo.InvariantCulture);
                return _vm.Player.Volume.ToString(CultureInfo.InvariantCulture);
            case "window":
                _window.WindowState = arg == "min" ? WindowState.Minimized : WindowState.Normal;
                return _window.WindowState.ToString();
            case "scan":
            {
                // A library scan of the music folders (reads tags; writes only the profile's library files).
                var started = Stopwatch.GetTimestamp();
                _ = _library.ScanAsync(_vm.Settings.GetSettings().MusicFolders).ContinueWith(t =>
                    Ack("scan finished", t.IsFaulted ? "error" : "ok",
                        $"{Stopwatch.GetElapsedTime(started).TotalSeconds:F1}s {t.Exception?.GetBaseException().Message}"),
                    TaskScheduler.Default);
                return "started";
            }
            case "warmup":
                // Settings page warm-up on/off, to weigh its memory against first-visit time.
                Views.SettingsView.WarmUpEnabled = arg == "on";
                return Views.SettingsView.WarmUpEnabled.ToString();
            case "tip":
                return Tip(arg);
            case "visuals":
            {
                // Every visible visual whose bounds hold the window point (DIPs), back to front, with
                // its fill and opacity: what paints a given pixel (12-01, the band over the video).
                var xy = arg.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var point = new Avalonia.Point(double.Parse(xy[0], CultureInfo.InvariantCulture), double.Parse(xy[1], CultureInfo.InvariantCulture));
                var sb = new StringBuilder();
                foreach (var v in Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(_window))
                {
                    if (!v.IsEffectivelyVisible || Avalonia.VisualExtensions.TranslatePoint(v, default, _window) is not { } at) continue;
                    if (!new Avalonia.Rect(at, v.Bounds.Size).Contains(point)) continue;
                    var fill = v switch
                    {
                        Avalonia.Controls.Border b => b.Background?.ToString(),
                        Avalonia.Controls.Panel p => p.Background?.ToString(),
                        Avalonia.Controls.Shapes.Shape sh => sh.Fill?.ToString(),
                        Avalonia.Controls.Image im => "image",
                        Noctis.Controls.VideoBackdrop vb => $"video frame={vb.HasFrame} active={vb.IsActive} stream={vb.HasVideoStream} src={System.IO.Path.GetFileName(vb.Source ?? "")}",
                        _ => null,
                    };
                    sb.Append(CultureInfo.InvariantCulture,
                        $"{v.GetType().Name}#{(v as Avalonia.Controls.Control)?.Name} {at.X:F0},{at.Y:F0} {v.Bounds.Width:F0}x{v.Bounds.Height:F0} op={v.Opacity:F2} z={v.ZIndex} fill={fill}\n");
                }
                var file = Path.Combine(Path.GetDirectoryName(_cmdPath)!, "visuals.txt");
                File.WriteAllText(file, sb.ToString());
                return file;
            }
            case "chromeleave":
                // Posted mouse moves come with an immediate pointer-left from the system (the real
                // cursor is elsewhere): "ignore" lets a script see the lyrics page's switch come back.
                Views.LyricsView.IgnorePointerLeaveForDrive = arg == "ignore";
                return Views.LyricsView.IgnorePointerLeaveForDrive.ToString();
            case "chrome":
                return (Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(_window).OfType<Views.LyricsView>().FirstOrDefault() is { } page)
                    ? $"shown={page.IsMusicVideoChromeShown} timer={page.IsChromeTimerRunning}"
                    : "no lyrics page";
            case "snap":
                return Snapshot(arg);
            case "gpu":
                // Skia's GPU resource cache as of the last frame the probe drew; asks for a fresh
                // read, so send it twice a moment apart ("gpu purge" / "gpu purgeall" purge first).
                _gpu?.Request(arg == "purge" ? 1 : arg == "purgeall" ? 2 : 0);
                return _gpu is null ? "no probe" : GpuCacheProbe.Describe();
            case "native":
                return $"label={arg} " + NativeMemorySplit.Describe();
            case "styles":
                return StyleInstanceCensus.Write(_window, Path.Combine(Path.GetDirectoryName(_ackPath)!, $"styles-{arg}.txt"));
            case "releasetiming":
            {
                // The Settings release's wait after close and its retry period, in seconds (measurements).
                var s = arg.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                Views.SettingsView.ReleaseAfterClosed = TimeSpan.FromSeconds(double.Parse(s[0], CultureInfo.InvariantCulture));
                Views.SettingsView.ReleaseRetry = TimeSpan.FromSeconds(double.Parse(s[1], CultureInfo.InvariantCulture));
                return $"{Views.SettingsView.ReleaseAfterClosed.TotalSeconds}/{Views.SettingsView.ReleaseRetry.TotalSeconds}";
            }
            case "quiet":
                return (_window as Views.MainWindow)?.IsQuietMomentNow().ToString() ?? "no window";
            case "settingsrelease":
            {
                // The Settings sheet's after-close release, now instead of minutes later.
                if (_window.FindControl<ContentControl>("SettingsViewHost")?.Content is not Views.SettingsView sv) return "no view";
                var outcome = sv.CanRelease();
                if (outcome != Views.SettingsView.ReleaseOutcome.Release) return outcome.ToString();
                var swapStarted = Stopwatch.GetTimestamp();
                var released = (_window as Views.MainWindow)?.ReleaseSettingsView() == true;
                return $"released={released} {Stopwatch.GetElapsedTime(swapStarted).TotalMilliseconds:F0}ms";
            }
            case "where":
            {
                // Window bounds (DIPs) of the first visible control carrying the class.
                foreach (var v in Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(_window))
                    if (v is Control c && c.IsEffectivelyVisible && c.Classes.Contains(arg)
                        && Avalonia.VisualExtensions.TranslatePoint(c, default, _window) is { } at)
                        return string.Create(CultureInfo.InvariantCulture, $"{at.X:F0} {at.Y:F0} {c.Bounds.Width:F0} {c.Bounds.Height:F0}");
                return "none";
            }
            case "deck":
            {
                // The page deck's kept sections, least recently shown first; "deck off|on" sets
                // whether hidden sections stay styled.
                if (arg is "on" or "off") Controls.PageDeck.KeepSections = arg == "on";
                var deck = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(_window).OfType<Controls.PageDeck>().FirstOrDefault();
                return deck is null ? "no deck" : $"keep={Controls.PageDeck.KeepSections} kept=" + string.Join(",", deck.KeptViews.Select(v => v.GetType().Name));
            }
            case "timed":
            {
                // Runs a command, then acks again when the second frame after it starts: the frame
                // that shows its result has been drawn (open time as the user sees it).
                var started = Stopwatch.GetTimestamp();
                var inner = Run(arg);
                var frames = 0;
                void OnFrame(TimeSpan _)
                {
                    if (++frames < 2) { _window.RequestAnimationFrame(OnFrame); return; }
                    Ack("timed-frame " + arg, "ok", $"{Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0}ms to the second frame");
                }
                _window.RequestAnimationFrame(OnFrame);
                return inner;
            }
            case "search":
                // The top bar's search text, as typed (one command per keystroke).
                _vm.TopBar.SearchText = arg;
                return arg;
            case "propdump":
                return StyledValueDump.Write(_window, Path.Combine(Path.GetDirectoryName(_ackPath)!, $"props-{arg}.txt"));
            case "snapaggr":
                // As snapgc, but the collection also gives freed memory back to the OS.
                GcWatch.Asking("MemoryProbeDriver.snapaggr");
                GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                return Snapshot(arg);
            case "snapgc":
                GcWatch.Asking("MemoryProbeDriver.snapgc");
                GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
                GC.WaitForPendingFinalizers();
                GcWatch.Asking("MemoryProbeDriver.snapgc");
                GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
                return Snapshot(arg);
            default:
                throw new ArgumentException("unknown command");
        }
    }

    private Control? _tipOwner;

    private string Tip(string arg)
    {
        if (_tipOwner != null) ToolTip.SetIsOpen(_tipOwner, false);
        _tipOwner = null;
        if (arg == "off") return "closed";
        var xy = arg.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var point = new Avalonia.Point(double.Parse(xy[0], CultureInfo.InvariantCulture), double.Parse(xy[1], CultureInfo.InvariantCulture));
        for (var v = Avalonia.Input.InputExtensions.InputHitTest(_window, point) as Avalonia.Visual; v != null; v = Avalonia.VisualTree.VisualExtensions.GetVisualParent(v))
        {
            if (v is Control c && ToolTip.GetTip(c) != null)
            {
                _tipOwner = c;
                ToolTip.SetIsOpen(c, true);
                return $"{c.GetType().Name} {c.Name}";
            }
        }
        return "no tooltip there";
    }

    private static string Snapshot(string label)
    {
        using var proc = Process.GetCurrentProcess();
        var info = GC.GetGCMemoryInfo(GCKind.Any);
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture,
            $"label={label} privateMB={proc.PrivateMemorySize64 / 1048576.0:F1} wsMB={proc.WorkingSet64 / 1048576.0:F1} " +
            $"managedMB={GC.GetTotalMemory(false) / 1048576.0:F1} heapMB={info.HeapSizeBytes / 1048576.0:F1} " +
            $"committedMB={info.TotalCommittedBytes / 1048576.0:F1} fragMB={info.FragmentedBytes / 1048576.0:F1}");
        string[] gens = { "gen0", "gen1", "gen2", "loh", "poh" };
        var genInfo = info.GenerationInfo;
        for (var i = 0; i < gens.Length && i < genInfo.Length; i++)
            sb.Append(CultureInfo.InvariantCulture, $" {gens[i]}MB={genInfo[i].SizeAfterBytes / 1048576.0:F1}");
        sb.Append(CultureInfo.InvariantCulture,
            $" gcs={GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)} " +
            $"artMB={ArtworkCache.ResidentBytes / 1048576.0:F1} artCount={ArtworkCache.Count} artLive={ArtworkCache.LiveBitmapCount} " +
            $"threads={proc.Threads.Count} handles={proc.HandleCount}");
        return sb.ToString();
    }

    private void Ack(string cmd, string status, string info)
    {
        try
        {
            lock (_ackGate)
                File.AppendAllText(_ackPath, $"{DateTime.Now:HH:mm:ss.fff}|{cmd}|{status}|{info}\n");
        }
        catch (IOException) { }
    }
}

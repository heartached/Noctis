using System.Reflection;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Controls;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using SkiaSharp;
using Xunit;
using Track = Noctis.Models.Track;

namespace Noctis.Tests;

/// <summary>
/// Owner 12-16 (pictures): scrolled to the end, What's New's scroll bar ran out through the
/// card's rounded lower right corner, the same cut the Search Lyrics preview well had. A bar
/// that runs into a rounded edge of something that clips it (or paints a rounded fill under
/// it) is cut by the curve. This opens the real views (every pop-up window, the main window's
/// Settings and Artist About cards, a Settings drop-down, a long menu, the mini player's
/// queue), lets every list that could scroll show its bar as a long list would, scrolls each
/// to the top and to the end, and checks that the four corners of the bar's box (its full
/// width, the width it widens to on hover) and of its thumb lie inside the rounded shape of
/// every ancestor that clips to one or draws one.
/// </summary>
public class ScrollBarCorner1216Tests
{
    private readonly ITestOutputHelper _o;
    public ScrollBarCorner1216Tests(ITestOutputHelper o) => _o = o;

    private static void EnsureAppStyles()
    {
        AddToPlaylistDialogTests.EnsureAppStyles();
        var app = Application.Current!;
        if (!app.Resources.TryGetResource("PageLineSparkle", null, out _))
            app.Resources.MergedDictionaries.Add(new Avalonia.Markup.Xaml.Styling.ResourceInclude(new Uri("avares://Noctis/"))
                { Source = new Uri("avares://Noctis.UI/Assets/IconsPages.axaml") });
    }

    private static async Task Settle(int ms = 700)
    {
        var end = Environment.TickCount64 + ms;
        while (Environment.TickCount64 < end)
        {
            Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(8);
        }
        Dispatcher.UIThread.RunJobs();
    }

    // ── The check ──────────────────────────────────────────────────────

    private static bool Shows(IBrush? b) => b switch
    {
        null => false,
        ISolidColorBrush s => s.Color.A > 0 && s.Opacity > 0,
        _ => b.Opacity > 0,
    };

    /// <summary>The rounded shape <paramref name="v"/> clips to or paints (a Border, a
    /// ContentPresenter, a GlassPanel: a CornerRadius with a clip, a fill or a rim), else null.</summary>
    private static CornerRadius? RoundedShape(Visual v)
    {
        var t = v.GetType();
        if (t.GetProperty("CornerRadius", BindingFlags.Public | BindingFlags.Instance) is not { } crp
            || crp.PropertyType != typeof(CornerRadius)) return null;
        var cr = (CornerRadius)crp.GetValue(v)!;
        if (cr.TopLeft <= 0 && cr.TopRight <= 0 && cr.BottomRight <= 0 && cr.BottomLeft <= 0) return null;
        var bg = t.GetProperty("Background", BindingFlags.Public | BindingFlags.Instance)?.GetValue(v) as IBrush;
        var rim = t.GetProperty("BorderBrush", BindingFlags.Public | BindingFlags.Instance)?.GetValue(v) as IBrush;
        var rimW = t.GetProperty("BorderThickness", BindingFlags.Public | BindingFlags.Instance)?.GetValue(v) is Thickness th
            ? th.Left + th.Right + th.Top + th.Bottom : 0;
        return v.ClipToBounds || Shows(bg) || (rimW > 0 && Shows(rim)) ? cr : null;
    }

    /// <summary>Null when <paramref name="p"/> lies inside the rounded rect (0,0,<paramref name="s"/>)
    /// of corner radii <paramref name="cr"/>, else where it leaves it.</summary>
    internal static string? Outside(Point p, Size s, CornerRadius cr, double eps = 0.5)
    {
        if (p.X < -eps || p.Y < -eps || p.X > s.Width + eps || p.Y > s.Height + eps) return "past the edge";
        double max = Math.Min(s.Width, s.Height) / 2;
        var radii = new[] { cr.TopLeft, cr.TopRight, cr.BottomRight, cr.BottomLeft };
        string[] names = { "top-left", "top-right", "bottom-right", "bottom-left" };
        for (var i = 0; i < 4; i++)
        {
            var r = Math.Min(radii[i], max);
            if (r <= 0) continue;
            double cx = i is 0 or 3 ? r : s.Width - r, cy = i is 0 or 1 ? r : s.Height - r;
            bool inX = i is 0 or 3 ? p.X < cx : p.X > cx, inY = i is 0 or 1 ? p.Y < cy : p.Y > cy;
            if (!inX || !inY) continue;
            var d = Math.Sqrt((p.X - cx) * (p.X - cx) + (p.Y - cy) * (p.Y - cy));
            if (d > r + eps) return $"in the {names[i]} curve (r={r:0.#}, {d - r:0.#} px out)";
        }
        return null;
    }

    [Fact]
    public void Outside_ReadsTheCurve()
    {
        var size = new Size(100, 100);
        var cr = new CornerRadius(30);
        Assert.Null(Outside(new Point(100, 70), size, cr));      // where the straight edge ends
        Assert.Null(Outside(new Point(91, 91), size, cr));       // on the curve, inside
        Assert.NotNull(Outside(new Point(100, 80), size, cr));   // the corner of a bar run to the end
        Assert.NotNull(Outside(new Point(97, 97), size, cr));
        Assert.Null(Outside(new Point(50, 100), size, cr));      // the straight bottom edge
    }

    private static string NameOf(Visual v)
    {
        var parts = new List<string>();
        foreach (var a in v.GetSelfAndVisualAncestors().Take(40))
        {
            if (a is TopLevel) break;
            if (a is Control c && !string.IsNullOrEmpty(c.Name) && !c.Name!.StartsWith("PART_"))
            {
                parts.Add(c.Name!);
                if (parts.Count >= 2) break;
            }
        }
        return parts.Count == 0 ? v.GetType().Name : string.Join(" in ", parts);
    }

    /// <summary>
    /// Every vertical bar under <paramref name="root"/> that can show: its viewer allows one and
    /// has the room to scroll a list (a one-line text box never scrolls down). A list too short to
    /// scroll here has its bar shown, which puts it where a long list puts it (the bar has its own
    /// column, so its box does not depend on how long the list is). Each is scrolled to the top
    /// and to the end.
    /// </summary>
    internal static async Task<List<string>> Offenders(string surface, Visual root, List<string>? log = null)
    {
        var found = new List<string>();
        var viewers = root.GetSelfAndVisualDescendants().OfType<ScrollViewer>()
            .Where(s => s.IsEffectivelyVisible && s.Bounds.Height >= 60 && s.Bounds.Width >= 40)
            .Where(s => s.VerticalScrollBarVisibility is ScrollBarVisibility.Auto or ScrollBarVisibility.Visible)
            .Where(s => s.TemplatedParent is not TextBox tb || tb.AcceptsReturn || tb.TextWrapping != TextWrapping.NoWrap)
            .ToList();
        var forced = new List<ScrollViewer>();
        foreach (var sv in viewers)
            if (sv.VerticalScrollBarVisibility == ScrollBarVisibility.Auto && sv.Extent.Height <= sv.Viewport.Height + 1)
            {
                sv.SetCurrentValue(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Visible);
                forced.Add(sv);
            }
        if (forced.Count > 0) await Settle(80);
        foreach (var sv in viewers)
        {
            var bar = sv.GetVisualDescendants().OfType<ScrollBar>()
                .FirstOrDefault(b => b.TemplatedParent == sv && b.Orientation == Orientation.Vertical);
            if (bar is not { IsEffectivelyVisible: true } || bar.Bounds.Height < 1) continue;
            var name = NameOf(sv);
            log?.Add($"{surface}: {name} bar {bar.Bounds.Width:0}x{bar.Bounds.Height:0} margin {bar.Margin}");
            foreach (var end in new[] { "top", "end" })
            {
                sv.Offset = new Vector(sv.Offset.X, end == "top" ? 0 : Math.Max(0, sv.Extent.Height - sv.Viewport.Height));
                sv.UpdateLayout();
                var boxes = new List<(string What, Visual Box)> { ("bar", bar) };
                if (bar.GetVisualDescendants().OfType<Thumb>().FirstOrDefault() is { IsEffectivelyVisible: true } thumb)
                    boxes.Add(("thumb", thumb));
                if (Hit(bar, boxes) is { } hit)
                    found.Add($"{surface}: {name}, scrolled to the {end}: {hit}; bar margin {bar.Margin}");
            }
        }
        foreach (var sv in forced) sv.ClearValue(ScrollViewer.VerticalScrollBarVisibilityProperty);
        return found;
    }

    private static string? Hit(ScrollBar bar, List<(string What, Visual Box)> boxes)
    {
        foreach (var a in bar.GetVisualAncestors())
        {
            if (a is TopLevel) break;
            if (RoundedShape(a) is not { } cr) continue;
            foreach (var (what, v) in boxes)
            {
                var s = v.Bounds.Size;
                foreach (var c in new[] { new Point(0, 0), new Point(s.Width, 0), new Point(s.Width, s.Height), new Point(0, s.Height) })
                    if (v.TranslatePoint(c, a) is { } p && Outside(p, a.Bounds.Size, cr) is { } why)
                        return $"the {what}'s corner ({p.X:0.#},{p.Y:0.#}) is {why} of {a.GetType().Name} "
                            + $"{(a as Control)?.Name} {a.Bounds.Width:0.#}x{a.Bounds.Height:0.#} (r={cr.BottomRight:0.#}, clips={a.ClipToBounds})";
            }
        }
        return null;
    }

    /// <summary>Shows <paramref name="c"/> and its hidden ancestors (as their state would);
    /// returns what to hide again.</summary>
    private static List<Visual> Reveal(Visual c)
    {
        var shown = new List<Visual>();
        foreach (var a in c.GetSelfAndVisualAncestors())
        {
            if (a is TopLevel) break;
            if (!a.IsVisible) { a.SetCurrentValue(Visual.IsVisibleProperty, true); shown.Add(a); }
        }
        return shown;
    }

    private static void Hide(List<Visual> shown)
    {
        foreach (var a in shown) a.SetCurrentValue(Visual.IsVisibleProperty, false);
    }

    /// <summary>The window as it opens, every tab of every TabControl, and every list that is
    /// hidden in the state it opens in (one at a time, shown as its own state would).</summary>
    private static async Task<List<string>> SweepWindow(string surface, Window w, List<string>? log = null)
    {
        var found = await Offenders(surface, w, log);
        foreach (var tabs in w.GetVisualDescendants().OfType<TabControl>().Where(t => t.IsEffectivelyVisible).ToList())
        {
            var start = tabs.SelectedIndex;
            for (var i = 0; i < tabs.ItemCount; i++)
            {
                if ((tabs.ContainerFromIndex(i) ?? tabs.Items[i]) is not TabItem item) continue;
                var shown = Reveal(item);
                tabs.SelectedIndex = i;
                await Settle(120);
                if (tabs.GetVisualDescendants().OfType<ContentPresenter>().FirstOrDefault(p => p.Name == "PART_SelectedContentHost") is { } content)
                    found.AddRange(await Offenders($"{surface} › {item.Header}", content, log));
                Hide(shown);
            }
            tabs.SelectedIndex = start;
        }
        var hidden = w.GetLogicalDescendants().OfType<Control>()
            .Where(c => c is ScrollViewer or ListBox or TextBox { AcceptsReturn: true })
            .Where(c => !c.IsEffectivelyVisible && c.FindLogicalAncestorOfType<TabItem>() == null).ToList();
        foreach (var c in hidden)
        {
            var shown = Reveal(c);
            await Settle(60);
            if (c.IsEffectivelyVisible) found.AddRange(await Offenders($"{surface} (shown {NameOf(c)})", c, log));
            Hide(shown);
        }
        return found.Distinct().ToList();
    }

    // ── Every pop-up window ────────────────────────────────────────────

    private static IEnumerable<Type> WindowTypes() => typeof(MainWindow).Assembly.GetTypes()
        .Where(t => typeof(Window).IsAssignableFrom(t) && !t.IsAbstract && t != typeof(MainWindow)
                    && t.GetConstructor(Type.EmptyTypes) != null)
        .OrderBy(t => t.Name);

    public static IEnumerable<object[]> Windows() => WindowTypes().Select(t => new object[] { t.Name });

    /// <summary>Every window (the ~40 PillDialogHost pop-ups, the mini player, the editors),
    /// opened as it is built, without a view model: its lists show their bars where a long list
    /// would put them.</summary>
    [AvaloniaTheory]
    [MemberData(nameof(Windows))]
    public async Task EveryWindow_KeepsItsScrollBarsInsideItsRoundedCorners(string typeName)
    {
        EnsureAppStyles();
        var type = WindowTypes().Single(t => t.Name == typeName);
        var w = (Window)Activator.CreateInstance(type)!;
        w.Width = 1280;
        w.Height = 860;
        w.RequestedThemeVariant = ThemeVariant.Dark;
        w.Show();
        try
        {
            await Settle();
            var log = new List<string>();
            var found = await SweepWindow(typeName, w, log);
            foreach (var l in log.Distinct()) _o.WriteLine(l);
            Assert.True(found.Count == 0, string.Join("\n", found));
        }
        finally { w.Close(); }
    }

    /// <summary>The cheap guard: every pop-up built on PillDialogHost is in the sweep above (it can
    /// be built without arguments), so a new one is checked without anyone adding it.</summary>
    [Fact]
    public void EveryPillPopUp_IsInTheSweep()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !Directory.Exists(System.IO.Path.Combine(root.FullName, "src", "Noctis", "Views"))) root = root.Parent;
        Assert.NotNull(root);
        var views = System.IO.Path.Combine(root!.FullName, "src", "Noctis", "Views");
        var swept = WindowTypes().Select(t => t.Name).ToHashSet();
        var pills = Directory.EnumerateFiles(views, "*.axaml")
            .Where(f => System.Text.RegularExpressions.Regex.IsMatch(File.ReadAllText(f), @"<\w+:PillDialogHost\b"))
            .Select(f => System.IO.Path.GetFileNameWithoutExtension(f))
            .Where(n => n != nameof(MainWindow)).ToList();
        Assert.True(pills.Count >= 38, $"only {pills.Count} pill pop-ups found");
        var missing = pills.Where(p => !swept.Contains(p)).ToList();
        Assert.True(missing.Count == 0, "not in the sweep: " + string.Join(", ", missing));
    }

    // ── What's New, the owner's case, with real notes ─────────────────

    private static string LongNotes()
    {
        var sb = new StringBuilder("## What's Changed\n\n");
        foreach (var group in new[] { "Fixed", "Added", "Improved" })
        {
            sb.Append("### ").Append(group).Append("\n\n");
            for (var i = 1; i <= 14; i++)
                sb.Append("- ").Append(group).Append(" the scroll bar in pop-ups staying inside the rounded card, line ")
                  .Append(i).Append(". (#").Append(300 + i).Append(")\n");
            sb.Append('\n');
        }
        return sb.ToString();
    }

    [AvaloniaFact]
    public async Task WhatsNew_ScrolledToTheEnd_TheBarStaysInsideTheCardsCorner()
    {
        EnsureAppStyles();
        var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "NoctisTests", "wn-bar-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        new WhatsNewCache(dir).Save(new WhatsNewCacheEntry
        {
            Tag = "v1.8.0", PublishedAt = new DateTimeOffset(2026, 12, 14, 5, 0, 0, TimeSpan.Zero),
            Body = LongNotes(), FetchedUtc = DateTimeOffset.UtcNow,
        });
        var vm = new WhatsNewViewModel("1.8.0", new WhatsNewViewModelTests.FakeSource(), new WhatsNewCache(dir));
        var w = new WhatsNewDialog(vm)
        {
            RequestedThemeVariant = ThemeVariant.Dark, Width = 1000, Height = 820,
            Background = new SolidColorBrush(Color.Parse("#1C1C1C")),
        };
        w.Show();
        try
        {
            var host = w.GetVisualDescendants().OfType<PillDialogHost>().Single();
            var end = Environment.TickCount64 + 5000;
            while (Environment.TickCount64 < end && !(vm.IsLoaded && host.Card is { Opacity: > 0.999 })) await Settle(20);
            await Settle(400);
            var notes = w.FindControl<ScrollViewer>("NotesScroll")!;
            Assert.True(notes.Extent.Height > notes.Viewport.Height + 200, "the notes must scroll");
            var bar = notes.GetVisualDescendants().OfType<ScrollBar>().Single(b => b.TemplatedParent == notes && b.Orientation == Orientation.Vertical);
            Assert.True(bar.IsEffectivelyVisible);

            // The bar sits on the card's straight right edge and stops a full card radius above
            // its bottom; the notes still scroll down to the card's edge.
            var card = bar.GetVisualAncestors().OfType<Border>().First(b => b.ClipToBounds && b.CornerRadius.BottomRight >= 30);
            var corner = bar.TranslatePoint(new Point(bar.Bounds.Width, bar.Bounds.Height), card)!.Value;
            _o.WriteLine($"card {card.Bounds.Size}, bar bottom-right {corner}, notes {notes.Bounds}");
            Assert.True(corner.Y <= card.Bounds.Height - card.CornerRadius.BottomRight + 0.5, $"bar ends at {corner.Y:0.#} of {card.Bounds.Height:0.#}");
            Assert.Equal(card.Bounds.Height, notes.TranslatePoint(new Point(0, notes.Bounds.Height), card)!.Value.Y, 0);

            var found = await Offenders("What's New", w);
            Assert.True(found.Count == 0, string.Join("\n", found));

            notes.Offset = new Vector(0, notes.Extent.Height);
            await Settle(200);
            if (HeadlessTestApp.RealRendering && Environment.GetEnvironmentVariable("NOCTIS_SHOT_DIR") is { Length: > 0 } shots)
            {
                Directory.CreateDirectory(shots);
                // Hovered, as in the owner's picture: the thumb at its full width.
                ((IPseudoClasses)bar.Classes).Set(":pointerover", true);
                await Settle(300);
                var o = card.TranslatePoint(default, w)!.Value;
                var full = System.IO.Path.Combine(shots, "_whatsnew-full.png");
                w.CaptureRenderedFrame()!.Save(full);
                using (var bmp = SKBitmap.Decode(full))
                {
                    var rect = SKRectI.Intersect(new SKRectI((int)(o.X + card.Bounds.Width - 260), (int)(o.Y + card.Bounds.Height - 200),
                        (int)(o.X + card.Bounds.Width + 20), (int)(o.Y + card.Bounds.Height + 20)), new SKRectI(0, 0, bmp.Width, bmp.Height));
                    using var sub = new SKBitmap(rect.Width, rect.Height);
                    bmp.ExtractSubset(sub, rect);
                    using var img = SKImage.FromBitmap(sub);
                    using var data = img.Encode(SKEncodedImageFormat.Png, 100);
                    using var fs = File.Create(System.IO.Path.Combine(shots, "whatsnew-end-corner.png"));
                    data.SaveTo(fs);
                }
            }
        }
        finally
        {
            w.Close();
            try { Directory.Delete(dir, true); } catch { /* best effort */ }
        }
    }

    // ── The main window's cards: Settings (every page) and Artist About ──

    [AvaloniaFact]
    public async Task MainWindow_SettingsEveryPage_AndArtistAbout()
    {
        EnsureAppStyles();
        var settings = new SettingsViewModel(new TestPersistenceService(), new FakeLibraryService(), new FakeHistoryLog());
        var w = new MainWindow { Width = 1280, Height = 860, RequestedThemeVariant = ThemeVariant.Dark };
        var settingsHost = w.FindControl<ContentControl>("SettingsViewHost")!;
        settingsHost.DataContext = settings;
        settingsHost.Content = new SettingsView();
        w.Show();
        var found = new List<string>();
        var log = new List<string>();
        try
        {
            await Settle();
            var card = w.FindControl<Border>("SettingsCard")!;
            var shown = Reveal(card);
            foreach (var (tab, _) in SettingsView.TabPanels)
            {
                settings.SelectedSettingsTab = tab;
                await Settle(250);
                found.AddRange(await Offenders($"Settings › {tab}", card, log));
            }
            Hide(shown);

            // A long biography: the card at its tallest (MainWindow sizes it to its content, up
            // to ArtistAboutMaxHeight) and its text scrolling.
            var about = w.FindControl<Border>("ArtistAboutCard")!;
            shown = Reveal(about);
            about.Width = 680;
            about.Height = MainWindow.ArtistAboutMaxHeight(w.Height);
            await Settle(200);
            found.AddRange(await Offenders("Artist About", about, log));
            Hide(shown);

            found.AddRange(await Offenders("Main window", w, log));
        }
        finally { w.Close(); }
        foreach (var l in log.Distinct()) _o.WriteLine(l);
        Assert.Contains(log, l => l.StartsWith("Artist About: SheetScroll"));
        Assert.Contains(log, l => l.Contains("SettingsScrollViewer"));
        found = found.Distinct().ToList();
        Assert.True(found.Count == 0, string.Join("\n", found));
    }

    // ── Drop-downs and menus with long lists ──────────────────────────

    /// <summary>Settings' own pill drop-down (the EQ presets: Custom, the built-ins and the
    /// user's own can run past its height).</summary>
    [AvaloniaFact]
    public async Task SettingsPillDropDown_LongList()
    {
        EnsureAppStyles();
        var settings = new SettingsViewModel(new TestPersistenceService(), new FakeLibraryService(), new FakeHistoryLog());
        settings.SelectedSettingsTab = SettingsViewModel.TabAudio;
        var view = new SettingsView { DataContext = settings };
        var w = new Window { Width = 1280, Height = 1000, Content = view, RequestedThemeVariant = ThemeVariant.Dark };
        w.Show();
        try
        {
            await Settle(400);
            var combo = view.GetVisualDescendants().OfType<ComboBox>().First(c => c.Name == "EqPresetCombo");
            combo.ItemsSource = Enumerable.Range(1, 60).Select(i => $"Preset {i}").ToList();
            Reveal(combo);
            await Settle(50);
            combo.IsDropDownOpen = true;
            await Settle(400);
            var popup = combo.GetVisualDescendants().OfType<Popup>().Single(p => p.Name == "PART_Popup");
            Assert.True(popup.IsOpen);
            var log = new List<string>();
            var found = await Offenders("Settings drop-down", popup.Child!, log);
            foreach (var l in log) _o.WriteLine(l);
            Assert.NotEmpty(log);
            Assert.True(found.Count == 0, string.Join("\n", found));
        }
        finally { w.Close(); }
    }

    /// <summary>A long submenu (Link Tracks From ▸, Add to Playlist ▸): it scrolls with the pill
    /// bar (helpers:SubmenuScroller) inside the submenu card. The card style is shared by every
    /// ContextMenu and MenuFlyout.</summary>
    [AvaloniaFact]
    public async Task LongSubmenu()
    {
        EnsureAppStyles();
        var target = new Button { Content = "x", HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
        var w = new Window { Width = 1000, Height = 700, Content = target, RequestedThemeVariant = ThemeVariant.Dark };
        w.Show();
        try
        {
            var parent = new MenuItem { Header = "Add to Playlist" };
            foreach (var i in Enumerable.Range(1, 60)) parent.Items.Add(new MenuItem { Header = $"Playlist {i}" });
            var menu = new ContextMenu();
            menu.Items.Add(parent);
            target.ContextMenu = menu;
            menu.Open(target);
            await Settle(400);
            parent.IsSubMenuOpen = true;
            await Settle(500);
            var popup = parent.GetVisualDescendants().OfType<Popup>().First();
            Assert.True(popup.IsOpen);
            var log = new List<string>();
            var found = await Offenders("Submenu", popup.Child!, log);
            found.AddRange(await Offenders("Menu", menu, log));
            foreach (var l in log) _o.WriteLine(l);
            Assert.Contains(log, l => l.StartsWith("Submenu"));
            Assert.True(found.Count == 0, string.Join("\n", found));
            menu.Close();
        }
        finally { w.Close(); }
    }

    // ── The mini player's queue drawer ────────────────────────────────

    private sealed class NoLrcLib : ILrcLibService
    {
        public Task<LrcLibResult?> GetLyricsAsync(string artist, string trackName, double durationSeconds, CancellationToken ct = default) => Task.FromResult<LrcLibResult?>(null);
        public Task<List<LrcLibResult>> SearchLyricsAsync(string artist, string trackName, CancellationToken ct = default) => Task.FromResult(new List<LrcLibResult>());
    }

    private sealed class NoNetEase : INetEaseService
    {
        public Task<LrcLibResult?> SearchLyricsAsync(string artist, string trackName, double durationSeconds, CancellationToken ct = default) => Task.FromResult<LrcLibResult?>(null);
    }

    private sealed class NoMetadata : IMetadataService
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

    [AvaloniaTheory]
    [InlineData(nameof(MiniPlayerStyle.Classic))]
    [InlineData(nameof(MiniPlayerStyle.Pill))]
    [InlineData(nameof(MiniPlayerStyle.Sleeve))]
    public async Task MiniPlayer_QueueDrawer_LongQueue(string design)
    {
        EnsureAppStyles();
        var library = new FakeLibraryService();
        var player = new PlayerViewModel(new FakeAudioPlayer(), library, new TestPersistenceService(), new FakeAnimatedCoverService());
        var lyrics = new LyricsViewModel(player, new NoLrcLib(), new NoNetEase(), new NoMetadata(), new TestPersistenceService(), library);
        var settings = new SettingsViewModel(new TestPersistenceService(), library, new FakeHistoryLog());
        var vm = new MiniPlayerViewModel(player, lyrics, settings, library);
        vm.SetDesignCommand.Execute(design);
        player.ReplaceQueueAndPlay(Enumerable.Range(0, 60).Select(i => new Track { Title = $"Song {i}", Artist = "Artist", FilePath = $@"C:\t{i}.flac" }).ToList(), 0);
        var w = new MiniPlayerWindow { DataContext = vm, Width = 340, Height = 432 };
        w.Show();
        try
        {
            await Settle(300);
            vm.ToggleQueueDrawerCommand.Execute(null);
            var sheet = w.FindControl<Border>("DrawerSheet")!;
            sheet.Height = 220;
            await Settle(600);
            var log = new List<string>();
            var found = await Offenders($"Mini player ({design})", w, log);
            foreach (var l in log) _o.WriteLine(l);
            Assert.True(found.Count == 0, string.Join("\n", found));
        }
        finally { w.Close(); }
    }
}

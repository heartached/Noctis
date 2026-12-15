using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Threading;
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
/// GitHub #284: the "..." dots showed only before the first lyric and in breaks whose sung end
/// was known (word timing), so a plain LRC song (an LRCLIB download, Metallica's "Master of
/// Puppets" in the issue) kept its last line lit through a two-minute instrumental. Empty timed
/// lines ("[03:54.74]" alone, how LRCLIB marks a break) were dropped by the parser, and a plain
/// line with no end gave no gap to measure. Made-up lyrics, the timing shapes of real files.
/// </summary>
[Collection("MetadataServiceStatics")]
public class LyricsBreakDotsTests : IDisposable
{
    private static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);

    private static List<LyricLine> Load(string lrc)
    {
        var lines = LrcParser.Parse(lrc);
        LrcParser.InsertIntroPlaceholderIfNeeded(lines);
        LrcParser.InsertInterludePlaceholders(lines);
        return lines;
    }

    private static List<LyricLine> Breaks(List<LyricLine> lines) => lines.Where(l => l.IsInterlude).ToList();

    // ── (a) an empty timed line before a break ────────────────────────────────

    [Fact]
    public void An_empty_timed_line_before_a_long_gap_starts_the_dots_there()
    {
        var lines = Load("[00:01.00]one\n[00:04.00]two\n[00:07.00]\n[00:30.00]three");

        Assert.Equal(new[] { "one", "two", "...", "three" }, lines.Select(l => l.Text));
        var dots = lines[2];
        Assert.True(dots.IsIntroPlaceholder && dots.IsInterlude);
        Assert.Equal(S(7), dots.Timestamp);
        Assert.Equal(S(7), lines[3].BlankLineBefore);

        LrcParser.InsertInterludePlaceholders(lines);   // idempotent
        Assert.Single(Breaks(lines));
    }

    [Fact]
    public void Short_pauses_trailing_end_markers_and_same_time_blanks_give_no_dots()
    {
        // 4 s from the empty line to the next: a pause, not a break (InterludeMinGap 6 s).
        // "[00:17.00]" shares a line's time and the last one is an end marker: neither is a gap.
        var lines = Load("[00:01.00]one\n[00:05.00]\n[00:09.00]two\n[00:09.00]\n[00:12.00]three\n[00:15.00]");

        Assert.Empty(Breaks(lines));
        Assert.Equal(new[] { "one", "two", "three" }, lines.Select(l => l.Text));
        Assert.Equal(S(5), lines[1].BlankLineBefore);
        Assert.Null(lines[2].BlankLineBefore);
    }

    [Fact]
    public void A_leading_empty_line_is_the_intro_not_a_break()
    {
        var lines = Load("[00:00.00]\n[00:20.00]one\n[00:23.00]two");

        Assert.Empty(Breaks(lines));
        Assert.Single(lines, l => l.IsIntroPlaceholder);
        Assert.Equal(S(0), lines[0].Timestamp);
        Assert.Equal(S(0), lines[1].BlankLineBefore);
    }

    [Fact]
    public void Several_empty_lines_in_one_gap_start_the_dots_at_the_first()
    {
        var lines = Load("[00:01.00]one\n[00:04.00]\n[00:10.00]\n[00:30.00]two");
        Assert.Equal(S(4), Assert.Single(Breaks(lines)).Timestamp);
    }

    [Fact]
    public void Lrclib_master_of_puppets_with_empty_lines_dots_from_the_empty_line()
    {
        // The shape of LRCLIB 31906796 around the issue's 3:33: the shouted line, then the
        // record's empty line at 3:54.74, then the next sung line at 5:19.94.
        var lines = Load("[03:28.38]Line A\n[03:31.30](Line B, line B)\n[03:54.74]\n[05:19.94]Line C\n[05:24.37]Line D");
        var dots = Assert.Single(Breaks(lines));
        Assert.Equal(S(3 * 60 + 54.74), dots.Timestamp);
    }

    // ── (b) plain LRC, no empty line, no end ──────────────────────────────────

    [Fact]
    public void A_long_plain_lrc_gap_gets_dots_after_the_estimated_sung_length()
    {
        // LRCLIB 17087591's shape: the line at 3:27.96, nothing until 5:19.47.
        var lines = Load("[03:24.69]Line A\n[03:27.96]Line B\n[05:19.47]Line C");
        var dots = Assert.Single(Breaks(lines));
        Assert.Equal(S(3 * 60 + 27.96) + LrcParser.EstimatedSungLength, dots.Timestamp);
    }

    [Theory]
    [InlineData(19.9, false)]
    [InlineData(20.0, true)]
    [InlineData(60.0, true)]
    public void A_plain_lrc_gap_needs_20_seconds_start_to_start(double gap, bool dots)
    {
        var next = S(10 + gap);
        var lines = Load(FormattableString.Invariant($"[00:01.00]one\n[00:10.00]two\n[{(int)next.TotalMinutes:00}:{next.Seconds:00}.{next.Milliseconds / 10:00}]three"));
        Assert.Equal(dots, Breaks(lines).Count == 1);
    }

    [Fact]
    public void An_empty_line_overrides_the_estimate_either_way()
    {
        // Sung until 0:36 by the file's own mark: 4 s to the next line, no dots (the estimate
        // alone would have put them at 0:20, over the singing).
        Assert.Empty(Breaks(Load("[00:10.00]one\n[00:36.00]\n[00:40.00]two")));
        // Sung only until 0:13: dots from there, not from the estimate's 0:20.
        Assert.Equal(S(13), Assert.Single(Breaks(Load("[00:10.00]one\n[00:13.00]\n[00:40.00]two"))).Timestamp);
    }

    [Fact]
    public void A_start_tag_only_word_line_keeps_its_last_word_sweep()
    {
        // ELRC without an end tag: the last word starts at 0:19 and sweeps up to 2 s.
        var lines = Load("[00:10.00]<00:10.00>one <00:19.00>two\n[00:50.00]three");
        Assert.Equal(S(21) + LrcParser.InterludeDelay, Assert.Single(Breaks(lines)).Timestamp);
    }

    // ── (c) a known sung end ──────────────────────────────────────────────────

    [Fact]
    public void A_known_sung_end_wins_over_an_empty_line()
    {
        var lines = Load("[00:10.00]<00:10.00>one <00:11.00>two<00:12.00>\n[00:14.00]\n[00:30.00]three");
        Assert.Equal(S(12) + LrcParser.InterludeDelay, Assert.Single(Breaks(lines)).Timestamp);
    }

    [Fact]
    public void Ttml_breaks_get_dots_from_the_paragraph_end()
    {
        const string ttml = """
            <tt xmlns="http://www.w3.org/ns/ttml"><body><div>
            <p begin="00:01.000" end="00:03.000">one</p>
            <p begin="00:20.000" end="00:22.000">two</p>
            </div></body></tt>
            """;
        var (lines, _) = TtmlParser.Parse(ttml);
        LrcParser.InsertInterludePlaceholders(lines!);
        Assert.Equal(S(3) + LrcParser.InterludeDelay, Assert.Single(Breaks(lines!)).Timestamp);
    }

    // ── the timeline through a break ──────────────────────────────────────────

    [Fact]
    public void The_dots_take_over_from_the_line_fill_with_the_gap_and_hand_back_on_seek()
    {
        var lines = Load("[00:01.00]one\n[00:04.00]two\n[00:07.00]\n[00:30.00]three");
        var t = new LyricsTimeline(lines, TimeSpan.FromMilliseconds(80), TimeSpan.FromMilliseconds(80 + LineMotion.HalfTravelMs));
        var two = lines.First(l => l.Text == "two");
        var dots = lines.First(l => l.IsInterlude);
        var three = lines.First(l => l.Text == "three");

        t.Update(S(5));
        Assert.Same(two, t.ActiveLine);

        // Into the break: the last line un-highlights, the dots are the line and fill.
        t.Update(S(8));
        Assert.Same(dots, t.ActiveLine);
        Assert.False(two.IsActive);
        Assert.InRange(dots.InterludeProgress, 0.0, 0.1);

        // A seek deep into the gap.
        t.Update(S(28));
        Assert.Same(dots, t.ActiveLine);
        Assert.InRange(dots.InterludeProgress, 0.9, 1.0);

        // A seek back out before it: the line again, the dots at rest.
        t.Update(S(5));
        Assert.Same(two, t.ActiveLine);
        Assert.False(dots.IsActive);
        Assert.True(double.IsNaN(dots.InterludeProgress));

        // And past it.
        t.Update(S(31));
        Assert.Same(three, t.ActiveLine);
        Assert.False(dots.IsActive);
    }

    // ── nothing leaks into files ──────────────────────────────────────────────

    private const string WithBlanks =
        "[00:00.00]\n[00:03.00]one\n[00:05.00]two\n[00:07.00]\n[00:30.00]three\n[00:33.00]\n[00:36.00]four";

    [Fact]
    public void Serializing_the_lines_writes_the_empty_lines_back_and_never_the_dots()
    {
        var lines = Load(WithBlanks);
        Assert.Contains(lines, l => l.IsInterlude);
        Assert.Contains(lines, l => l.IsIntroPlaceholder && !l.IsInterlude);

        var lrc = TtmlParser.ToLrc(lines);

        Assert.Equal(WithBlanks, lrc);
        Assert.DoesNotContain("...", lrc);
    }

    [Fact]
    public void Plain_lyrics_keep_their_blank_lines()
    {
        // (d) unsynced text: SplitPlain keeps a verse break as an empty row.
        Assert.Equal(new[] { "one", "two", "", "three" }, LrcParser.SplitPlain("one\ntwo\n\nthree"));
    }

    // ── the lyrics page, its editors, and every surface ───────────────────────

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "noctis-breakdots-" + Guid.NewGuid().ToString("N"));

    public LyricsBreakDotsTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private string SongPath => Path.Combine(_dir, "song.mp3");
    private string SidecarPath => Path.Combine(_dir, "song.lrc");

    private sealed class StubLrcLib : ILrcLibService
    {
        public Task<LrcLibResult?> GetLyricsAsync(string artist, string trackName, double durationSeconds, CancellationToken ct = default)
            => Task.FromResult<LrcLibResult?>(null);
        public Task<List<LrcLibResult>> SearchLyricsAsync(string artist, string trackName, CancellationToken ct = default)
            => Task.FromResult(new List<LrcLibResult>());
    }

    private sealed class StubNetEase : INetEaseService
    {
        public Task<LrcLibResult?> SearchLyricsAsync(string artist, string trackName, double durationSeconds, CancellationToken ct = default)
            => Task.FromResult<LrcLibResult?>(null);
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
        bool IMetadataService.WriteAdvancedFields(string filePath, AdvancedTagIO.AdvancedFields fields,
            AdvancedTagIO.AdvancedFields original) => false;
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

    private static PlayerViewModel Player(FakeLibraryService? library = null) =>
        new(new FakeAudioPlayer(), library ?? new FakeLibraryService(), new TestPersistenceService(), new FakeAnimatedCoverService());

    /// <summary>The lyrics page with <see cref="WithBlanks"/> loaded from the .lrc beside the song.</summary>
    private async Task<(LyricsViewModel Vm, PlayerViewModel Player)> LoadPage(FakeLibraryService? library = null, string lrc = WithBlanks)
    {
        await File.WriteAllTextAsync(SidecarPath, lrc);
        library ??= new FakeLibraryService();
        var player = Player(library);
        var vm = new LyricsViewModel(player, new StubLrcLib(), new StubNetEase(), new StubMetadata(),
            new TestPersistenceService(), library);
        player.Duration = TimeSpan.FromSeconds(60);
        player.CurrentTrack = new Track { Title = "Song", Artist = "Test", FilePath = SongPath };
        vm.SetLyricsSurfaceVisible(true);
        vm.EnsureLyricsForCurrentTrack();
        var deadline = Environment.TickCount64 + 5000;
        while (Environment.TickCount64 < deadline && !(vm.IsSynced && vm.LyricLines.Count > 0 && vm.UnsyncedLines.Count > 0))
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(5);
        }
        Assert.True(vm.IsSynced, "the sidecar should load as synced lyrics");
        return (vm, player);
    }

    [AvaloniaFact]
    public async Task The_page_shows_the_break_dots_and_the_plain_tab_a_blank_row()
    {
        var (vm, _) = await LoadPage();

        Assert.Equal(new[] { "...", "one", "two", "...", "three", "four" }, vm.LyricLines.Select(l => l.Text));
        Assert.Equal(S(7), vm.LyricLines.Single(l => l.IsInterlude).Timestamp);
        // The verse breaks the file has between lines (not the leading one, nor the dots).
        Assert.Equal(new[] { "one", "two", "", "three", "", "four" }, vm.UnsyncedLines.Select(l => l.Text));
    }

    [AvaloniaFact]
    public async Task The_sync_editor_seeded_from_the_page_saves_the_empty_lines_as_they_were()
    {
        var (vm, player) = await LoadPage();
        var seed = vm.BuildSeedFromLoadedLines();
        Assert.Equal(WithBlanks, seed);

        var editor = new LrcEditorViewModel(player.CurrentTrack!, player, new StubMetadata(), seed, null)
            { SaveTarget = () => LyricsSaveTarget.Sidecar };
        await editor.SaveCommand.ExecuteAsync(null);

        var saved = (await File.ReadAllTextAsync(SidecarPath)).Replace("\r\n", "\n").TrimEnd('\n');
        Assert.Equal(WithBlanks, saved);
    }

    // A trailing end marker ("[00:40.00]" alone after the last line): no line on the page, but
    // the sync editor opened from the page used to save the file without it.
    private const string WithTrailing = WithBlanks + "\n[00:40.00]";

    [Fact]
    public void Serializing_the_lines_writes_a_trailing_end_marker_back()
    {
        var lines = Load(WithTrailing);
        Assert.Equal(new[] { "...", "one", "two", "...", "three", "four" }, lines.Select(l => l.Text));
        Assert.Equal(S(40), lines[^1].BlankLineAfter);
        Assert.Equal(WithTrailing, TtmlParser.ToLrc(lines));
    }

    [AvaloniaFact]
    public async Task The_sync_editor_seeded_from_the_page_keeps_a_trailing_end_marker()
    {
        var (vm, player) = await LoadPage(lrc: WithTrailing);
        Assert.Equal(new[] { "...", "one", "two", "...", "three", "four" }, vm.LyricLines.Select(l => l.Text));
        var seed = vm.BuildSeedFromLoadedLines();
        Assert.Equal(WithTrailing, seed);

        var editor = new LrcEditorViewModel(player.CurrentTrack!, player, new StubMetadata(), seed, null)
            { SaveTarget = () => LyricsSaveTarget.Sidecar };
        await editor.SaveCommand.ExecuteAsync(null);

        var saved = (await File.ReadAllTextAsync(SidecarPath)).Replace("\r\n", "\n").TrimEnd('\n');
        Assert.Equal(WithTrailing, saved);
    }

    [AvaloniaFact]
    public async Task Edit_info_timestamp_lyrics_keeps_the_empty_lines_when_a_row_is_retimed()
    {
        var track = new Track { Id = Guid.NewGuid(), Title = "T", Artist = "A", Album = "X", FilePath = "C:/nowhere/t.flac" };
        var library = new FakeLibraryService();
        library.TrackList.Add(track);
        var vm = new MetadataViewModel(track, new StubMetadata(), library, new TestPersistenceService(), new FakeAnimatedCoverService(),
            albumScoped: false, albumTracks: null);
        await vm.InitializeAsync();
        vm.ImportLyricsText(WithBlanks, "song.lrc");

        var four = vm.SyncedLyricLines.Single(l => l.DisplayText == "four");
        four.Nudge(forward: true);

        Assert.Equal(WithBlanks.Replace("[00:36.00]four", "[00:36.10]four"), vm.SyncedLyrics);
    }

    private static void PumpFor(int ms)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        do
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Thread.Sleep(4);
        } while (sw.ElapsedMilliseconds < ms);
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>The dots row realized for the break line, by its style class.</summary>
    private static StackPanel DotsRow(Visual root, LyricLine dots, string cssClass)
    {
        var row = root.GetVisualDescendants().OfType<StackPanel>()
            .FirstOrDefault(p => p.Classes.Contains(cssClass) && ReferenceEquals(p.DataContext, dots));
        Assert.True(row != null, $"no '{cssClass}' row for the break");
        Assert.True(row!.IsEffectivelyVisible, $"'{cssClass}' row for the break is hidden");
        Assert.True(row.Bounds.Height > 0, $"'{cssClass}' row for the break has no height");
        return row;
    }

    [AvaloniaFact]
    public async Task Every_lyrics_surface_draws_the_break_as_dots()
    {
        var library = new FakeLibraryService();
        var (vm, _) = await LoadPage(library);
        var dots = vm.LyricLines.Single(l => l.IsInterlude);

        var page = new LyricsView { DataContext = vm };
        var pageWin = new Window { Width = 1280, Height = 800, Content = page };
        var panel = new LyricsPanelView { DataContext = vm };
        var panelWin = new Window { Width = 420, Height = 800, Content = panel };
        try
        {
            pageWin.Show();
            panelWin.Show();
            PumpFor(200);
            DotsRow(page, dots, "interlude-dots");
            DotsRow(panel, dots, "panel-intro-dots");
        }
        finally { pageWin.Close(); panelWin.Close(); }

        // The mini player reads the same lines (MiniPlayerViewModel.Lyrics is this view model).
        var app = Application.Current!;
        if (!app.Resources.TryGetResource("SearchIcon", null, out _))
            app.Resources.MergedDictionaries.Add(new ResourceInclude((Uri?)null) { Source = new Uri("avares://Noctis.UI/Assets/Icons.axaml") });
        var settings = new SettingsViewModel(new TestPersistenceService(), library, new NoOpPlayHistoryService());
        var mini = new MiniPlayerViewModel(vm.Player, vm, settings, library);
        Assert.Same(vm.LyricLines, mini.Lyrics.LyricLines);
        var miniWin = new MiniPlayerWindow { DataContext = mini, Width = 340, Height = 432 };
        try
        {
            miniWin.Show();
            PumpFor(150);
            mini.ToggleLyricsFormCommand.Execute(null);
            PumpFor(700);
            DotsRow(miniWin, dots, "mini-intro-dots");
        }
        finally { miniWin.Close(); mini.Dispose(); }

        // Plugin lyric renderers get the break as an interlude line with no text.
        var info = PluginLyricLines.ToInfo(dots);
        Assert.True(info.IsInterlude);
        Assert.Equal("", info.Text);
    }

    /// <summary>Explicit only: NOCTIS_TEST_SKIA=1 and NOCTIS_LYRIC_BREAK_SHOTS = output folder.
    /// The page in the break (dots filling) and its Plain tab (blank rows at the breaks).</summary>
    [AvaloniaFact]
    public async Task Shots_break_dots_and_plain_tab()
    {
        var dir = Environment.GetEnvironmentVariable("NOCTIS_LYRIC_BREAK_SHOTS");
        if (!HeadlessTestApp.RealRendering || string.IsNullOrEmpty(dir)) return;
        Directory.CreateDirectory(dir);
        ArtistOverviewShotsTests.EnsureAppStyles();
        var (vm, _) = await LoadPage();
        var view = new LyricsView { DataContext = vm };
        var win = new Window
        {
            Width = 1400, Height = 900, Background = new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse("#22303C")),
            FontFamily = new Avalonia.Media.FontFamily("fonts:Inter#Inter"),
        };
        try
        {
            win.Show();
            win.Content = view;
            PumpFor(300);
            var update = typeof(LyricsViewModel).GetMethod("UpdateActiveLine",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            void At(double s) => update.Invoke(vm, new object[] { TimeSpan.FromSeconds(s) });
            for (var s = 4.0; s < 16; s += 1 / 30.0) At(s);
            PumpFor(1500);
            using (var bmp = win.CaptureRenderedFrame()!) bmp.Save(Path.Combine(dir, "break-16s.png"));
            vm.IsSyncTabSelected = false;
            vm.IsUnsyncTabSelected = true;
            PumpFor(800);
            using (var bmp = win.CaptureRenderedFrame()!) bmp.Save(Path.Combine(dir, "plain-tab.png"));
        }
        finally { win.Close(); }
    }

    // ── the phone ─────────────────────────────────────────────────────────────

    [Fact]
    public void The_phone_loader_inserts_the_break_dots_too()
    {
        var loaded = LyricsLoader.FromOnlineText(WithBlanks);
        Assert.NotNull(loaded);
        Assert.True(loaded!.IsSynced);
        Assert.Equal(S(7), Assert.Single(loaded.Lines, l => l.IsInterlude).Timestamp);
    }
}

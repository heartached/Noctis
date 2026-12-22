using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Helpers;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;
using Noctis.Services.Lyrics;
using Noctis.Services.LyricsStudio;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// GitHub #326 (AnonymousWP): "upgrade lyrics from plain-text and synced to word-synced right from
/// the artist page" and "the setting upgrades plain-text lyrics, but not synced to word-synced".
/// The artist page's ⋯ menu runs Find Lyrics over the artist's songs with "upgrade" on; Settings ▸
/// Lyrics ▸ Upgrade lyrics is a choice whose "To word-synced" also looks up line-synced lyrics.
/// No network: the sources are fakes.
/// </summary>
public class LyricsUpgrade326Tests : IDisposable
{
    private const string Elrc = "[00:01.00]<00:01.00>Hello <00:01.50>world<00:02.00>";
    private const string Lrc = "[00:01.00]Hello world";
    private const string OwnPlain = "My own plain words";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "NoctisTests", "lyr326-" + Guid.NewGuid().ToString("N"));
    private readonly FakeLibraryService _library = new();
    private readonly AppSettings _settings = new();
    private DateTime _clock = new(2026, 12, 21, 12, 0, 0, DateTimeKind.Utc);

    public LyricsUpgrade326Tests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private static LrcLibResult Word() => new() { SyncedLyrics = Elrc, PlainLyrics = "Hello world" };
    private static LrcLibResult Line() => new() { SyncedLyrics = Lrc, PlainLyrics = "Hello world" };
    private static LrcLibResult Plain() => new() { PlainLyrics = "Someone else's words" };

    private static LrcLibResult? Find(int rank) => rank switch { 1 => Plain(), 2 => Line(), 3 => Word(), _ => null };

    /// <summary>A source answering by song title; records who was asked.</summary>
    private sealed class Source(Func<string, LrcLibResult?> answer)
    {
        public readonly ConcurrentBag<string> Asked = new();
        public Func<string, CancellationToken, Task>? Hold;
        public LyricsBulkSource Bulk => new("A", _ => true, async (a, t, d, c) =>
        {
            Asked.Add(t);
            if (Hold is { } hold) await hold(t, c);
            return answer(t);
        });
    }

    /// <summary>The real bulk service, recording the options each run was given.</summary>
    private sealed class Recording(ILyricsBulkService inner) : ILyricsBulkService
    {
        public readonly List<LyricsBulkOptions> Options = new();
        public Task<LyricsBulkSummary> FetchAsync(IReadOnlyList<Track> tracks, IProgress<LyricsBulkProgress>? progress, CancellationToken ct)
            => FetchAsync(tracks, new LyricsBulkOptions(), progress, ct);
        public Task<LyricsBulkSummary> FetchAsync(IReadOnlyList<Track> tracks, LyricsBulkOptions options, IProgress<LyricsBulkProgress>? progress, CancellationToken ct)
        {
            lock (Options) Options.Add(options);
            return inner.FetchAsync(tracks, options, progress, ct);
        }
        public Task<int> RemoveAsync(IReadOnlyList<Track> tracks, IProgress<LyricsBulkProgress>? progress, CancellationToken ct)
            => inner.RemoveAsync(tracks, progress, ct);
    }

    private LyricsBulkService Service(Source source) => new(
        null!,
        new LyricsWriter(new LyricsSaveTargetTests.RecordingMetadata(), null,
            new AppWrittenSidecarRegistry(Path.Combine(_dir, "registry.json")), Path.Combine(_dir, "cache"))
        {
            SaveTarget = () => LyricsSaveTarget.Sidecar,
        },
        _library,
        () => _settings,
        () => new[] { source.Bulk },
        Path.Combine(_dir, "ledger.json"))
    {
        Clock = () => _clock,
        Delay = (t, _) => { _clock += t; return Task.CompletedTask; },
    };

    private Track NewTrack(string name, int have = 0)
    {
        var audio = Path.Combine(_dir, name + ".flac");
        File.WriteAllText(audio, "x");
        var t = new Track { Title = name, Artist = "Artist", FilePath = audio, SourceType = SourceType.Local, Duration = TimeSpan.FromMinutes(3) };
        SetHave(t, have);
        return t;
    }

    // What a song has, as a scan leaves it on its library row.
    private static void SetHave(Track t, int have)
    {
        switch (have)
        {
            case 1: t.Lyrics = OwnPlain; break;
            case 2: t.SyncedLyrics = Lrc; break;
            case 3: t.SyncedLyrics = Elrc; break;
        }
    }

    private static int RankOf(Track t) => LyricsFormatDetector.Detect(t.Lyrics, t.SyncedLyrics) switch
    {
        LyricsFormat.Elrc => 3,
        LyricsFormat.Lrc => 2,
        LyricsFormat.Plain => 1,
        _ => 0,
    };

    private string Side(Track t, string ext) => Path.ChangeExtension(t.FilePath!, ext);

    // ── The level comparison: every pair of what a song has and what is found ──

    [Theory]
    [InlineData(false)] // the artist page's run: Find Lyrics with "upgrade" on
    [InlineData(true)]  // Settings ▸ Upgrade lyrics ▸ To word-synced, as a lyrics view opens
    public async Task EveryPair_IsSavedOnlyWhenTheFindIsBetter(bool onOpen)
    {
        var tracks = new List<Track>();
        for (var have = 0; have <= 3; have++)
            for (var found = 1; found <= 3; found++)
                tracks.Add(NewTrack($"h{have}f{found}", have));
        var source = new Source(title => Find(title[3] - '0'));
        var options = onOpen ? MainWindowViewModel.UpgradeOnOpenOptions(lineSynced: true) : new LyricsBulkOptions(Upgrade: true);

        await Service(source).FetchAsync(tracks, options, null, CancellationToken.None);

        foreach (var t in tracks)
        {
            var have = t.Title![1] - '0';
            var found = t.Title[3] - '0';
            // Better only: plain → synced, line → word, nothing → anything (the on-open lookup saves synced finds only).
            var better = found > have && (!onOpen || found >= 2);
            Assert.True((better ? found : have) == RankOf(t), $"{t.Title}: has {RankOf(t)}");
            // Word-synced is the best there is: never looked up. The rest are asked.
            Assert.Equal(have < 3, source.Asked.Contains(t.Title));
        }
        // A song never lost what it had: equal or poorer finds wrote no file.
        Assert.False(File.Exists(Side(tracks.Single(t => t.Title == "h2f2"), ".lrc")));
        Assert.False(File.Exists(Side(tracks.Single(t => t.Title == "h3f3"), ".elrc")));
    }

    [Fact]
    public async Task OnOpen_PlainToSyncedOnly_LeavesLineSyncedAlone()
    {
        var source = new Source(_ => Word());
        var t = NewTrack("line", have: 2);

        var s = await Service(source).FetchAsync(new[] { t }, MainWindowViewModel.UpgradeOnOpenOptions(lineSynced: false), null, CancellationToken.None);

        Assert.Empty(source.Asked);
        Assert.Equal(1, s.Skipped);
        Assert.Equal(Lrc, t.SyncedLyrics);
    }

    [Fact]
    public async Task UsersOwnLrcFile_IsNeverOverwritten_AWordSyncedFindIsAddedBesideIt()
    {
        var source = new Source(_ => Word());
        var t = NewTrack("own");
        const string mine = "[00:01.00]My own timed line";
        File.WriteAllText(Side(t, ".lrc"), mine); // not written by the app: the user's own file

        var s = await Service(source).FetchAsync(new[] { t }, new LyricsBulkOptions(Upgrade: true), null, CancellationToken.None);

        Assert.Equal((1, 1), (s.WordSynced, s.Upgraded));
        Assert.Equal(mine, File.ReadAllText(Side(t, ".lrc")));
        Assert.Equal(Elrc, File.ReadAllText(Side(t, ".elrc")));
    }

    [Fact]
    public async Task UsersOwnLrcFile_AnEqualFind_ChangesNothing()
    {
        var source = new Source(_ => Line());
        var t = NewTrack("own-equal");
        const string mine = "[00:01.00]My own timed line";
        File.WriteAllText(Side(t, ".lrc"), mine);

        var s = await Service(source).FetchAsync(new[] { t }, new LyricsBulkOptions(Upgrade: true), null, CancellationToken.None);

        Assert.Equal(0, s.Synced + s.PlainOnly);
        Assert.Equal(mine, File.ReadAllText(Side(t, ".lrc")));
        Assert.False(File.Exists(Side(t, ".elrc")));
        Assert.Equal(string.Empty, t.SyncedLyrics ?? string.Empty);
    }

    // ── The artist page's run ──

    private (ArtistDetailViewModel Vm, FakeLibraryService Library) ArtistPage()
    {
        var adele = ArtistsToPlaylistTests.MakeAlbum("Twenty One", "Adele", ("a1", "Adele"), ("a2", "Adele"), ("a3", "Adele"));
        var bjork = ArtistsToPlaylistTests.MakeAlbum("Homogenic", "Bjork", ("b1", "Bjork"), ("duet", "Bjork feat. Adele"));
        var lib = new FakeLibraryService();
        ((List<Album>)lib.Albums).AddRange(new[] { adele, bjork });
        foreach (var t in adele.Tracks.Concat(bjork.Tracks))
        {
            t.FilePath = Path.Combine(_dir, t.Title + ".flac");
            t.SourceType = SourceType.Local;
            File.WriteAllText(t.FilePath, "x");
            lib.TrackList.Add(t);
        }
        lib.ArtistList.AddRange(new[] { ArtistsToPlaylistTests.A("Adele"), ArtistsToPlaylistTests.A("Bjork") });
        var persistence = new TestPersistenceService();
        var vm = new ArtistDetailViewModel("Adele", lib, new PlayerViewModel(new FakeAudioPlayer(), lib, persistence, new FakeAnimatedCoverService()),
            sidebar: new SidebarViewModel(persistence, lib));
        return (vm, lib);
    }

    [AvaloniaFact]
    public async Task ArtistRun_TakesExactlyTheArtistsSongs_AndSkipsEqualOrBetterOnes()
    {
        var (vm, lib) = ArtistPage();
        await ArtistsToPlaylistTests.PumpUntil(() => vm.GetAllTracks().Count == 4);
        IReadOnlyList<Track>? opened = null;
        vm.OpenUpgradeLyrics = t => { opened = t; return Task.CompletedTask; };

        await vm.UpgradeArtistLyricsCommand.ExecuteAsync(null);

        // Play All's songs: her releases, then the song she is featured on; never Bjork's own.
        Assert.NotNull(opened);
        Assert.Equal(new[] { "a1", "a2", "a3", "duet" }, opened!.Select(t => t.Title));

        var byTitle = lib.TrackList.ToDictionary(t => t.Title!);
        File.WriteAllText(Side(byTitle["a1"], ".elrc"), Elrc); // already word-synced (its own file)
        SetHave(byTitle["a2"], 2);                              // line-synced; the source has line-synced too
        SetHave(byTitle["a3"], 1);                              // plain
        SetHave(byTitle["duet"], 2);                            // line-synced; the source has word-synced
        SetHave(byTitle["b1"], 1);                              // not hers
        var source = new Source(title => title == "a2" ? Line() : Word());
        var service = new Recording(Service(source));

        var run = MetadataHelper.NewUpgradeRun(opened, service, prefs: new BulkLyricsOptionPrefs(false, false, false), settings: _settings);
        Assert.True(run.IsRunning); // started at once
        Assert.True(run.UpgradeExisting);
        await run.StartCommand.ExecutionTask!;
        Dispatcher.UIThread.RunJobs();

        Assert.True(Assert.Single(service.Options).Upgrade);
        Assert.Equal(new[] { "a2", "a3", "duet" }, source.Asked.OrderBy(t => t));
        Assert.Equal(Elrc, File.ReadAllText(Side(byTitle["a1"], ".elrc")));
        Assert.Equal(Lrc, byTitle["a2"].SyncedLyrics);
        Assert.False(File.Exists(Side(byTitle["a2"], ".elrc")));
        Assert.Equal(Elrc, File.ReadAllText(Side(byTitle["a3"], ".elrc")));
        Assert.Equal(Elrc, File.ReadAllText(Side(byTitle["duet"], ".elrc")));
        Assert.Equal(OwnPlain, byTitle["b1"].Lyrics);
        Assert.True(run.IsDone);
    }

    [AvaloniaFact]
    public async Task ArtistRun_DoesNotChangeTheTickedFindLyricsOptions()
    {
        var held = new TaskCompletionSource<LyricsBulkSummary>();
        var service = new HeldService(held.Task);

        var run = MetadataHelper.NewUpgradeRun(new[] { NewTrack("x", 1) }, service,
            prefs: new BulkLyricsOptionPrefs(Upgrade: false, Recheck: true, ReviewFirst: false), settings: _settings);

        // This run upgrades and keeps the user's Recheck (no save hook: their own "upgrade" choice stays as ticked).
        Assert.Equal(new LyricsBulkOptions(Upgrade: true, Recheck: true, RetryBusy: true), service.Options);
        held.SetResult(new LyricsBulkSummary(0, 0, 0, 1, 0));
        await run.StartCommand.ExecutionTask!;
        Assert.True(run.IsDone);
    }

    private sealed class HeldService(Task<LyricsBulkSummary> result) : ILyricsBulkService
    {
        public LyricsBulkOptions? Options;
        public CancellationToken Token;
        public Task<LyricsBulkSummary> FetchAsync(IReadOnlyList<Track> tracks, IProgress<LyricsBulkProgress>? progress, CancellationToken ct)
            => throw new NotSupportedException();
        public Task<LyricsBulkSummary> FetchAsync(IReadOnlyList<Track> tracks, LyricsBulkOptions options, IProgress<LyricsBulkProgress>? progress, CancellationToken ct)
        {
            Options = options;
            Token = ct;
            return result;
        }
        public Task<int> RemoveAsync(IReadOnlyList<Track> tracks, IProgress<LyricsBulkProgress>? progress, CancellationToken ct) => Task.FromResult(0);
    }

    [AvaloniaFact]
    public async Task ArtistRun_Stop_EndsTheLookup_NothingMoreIsAskedOrSaved()
    {
        var gotFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new Source(_ => Word())
        {
            // Every lookup waits until the run is stopped.
            Hold = async (_, ct) => { gotFirst.TrySetResult(); await Task.Delay(Timeout.Infinite, ct); },
        };
        var tracks = Enumerable.Range(0, 6).Select(i => NewTrack("s" + i, 1)).ToList();

        var run = MetadataHelper.NewUpgradeRun(tracks, Service(source), prefs: null, settings: _settings);
        await gotFirst.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(run.IsRunning);
        run.StopCommand.Execute(null);
        await run.StartCommand.ExecutionTask!.WaitAsync(TimeSpan.FromSeconds(10));
        Dispatcher.UIThread.RunJobs();

        Assert.False(run.IsRunning);
        Assert.InRange(source.Asked.Count, 1, 2); // two songs in flight at most, the rest never asked
        Assert.All(tracks, t => Assert.False(File.Exists(Side(t, ".elrc"))));
        Assert.All(tracks, t => Assert.Equal(OwnPlain, t.Lyrics));
    }

    [AvaloniaFact]
    public void ArtistPage_HeaderMenu_HasUpgradeLyrics_BoundToTheCommand()
    {
        ArtistsToPlaylistTests.EnsureAppStyles();
        var (vm, _) = ArtistPage();
        var opened = new List<IReadOnlyList<Track>>();
        vm.OpenUpgradeLyrics = t => { opened.Add(t); return Task.CompletedTask; };
        var view = new ArtistDetailView { DataContext = vm };
        var win = new Window { Width = 1280, Height = 900, Content = view };
        win.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            var header = Loc.T("ArtistDetail.UpgradeLyrics");
            // The flyout's rows bind their commands when it opens: found by a fixed row's label.
            var addPlaylist = Loc.T("ArtistDetail.AddPlaylist");
            var owner = view.GetVisualDescendants().OfType<Button>()
                .Single(b => b.Flyout is MenuFlyout f && f.Items.OfType<MenuItem>().Any(m => Equals(m.Header, addPlaylist)));
            var flyout = (MenuFlyout)owner.Flyout!;
            flyout.ShowAt(owner);
            Dispatcher.UIThread.RunJobs();
            var item = flyout.Items.OfType<MenuItem>().Single(m => m.Command == vm.UpgradeArtistLyricsCommand);
            Assert.Equal(header, item.Header);
            Assert.True(item.IsVisible);
            // In the library group, just before Send to Folder (which ends the group).
            var rows = flyout.Items.ToList();
            Assert.Equal(rows.IndexOf(rows.OfType<MenuItem>().Single(m => m.Command == vm.SendArtistToFolderCommand)) - 1, rows.IndexOf(item));
            flyout.Hide();

            item.Command!.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(new[] { "a1", "a2", "a3", "duet" }, Assert.Single(opened).Select(t => t.Title));
        }
        finally { win.Close(); }
    }

    // ── Settings ▸ Lyrics ▸ Upgrade lyrics ──

    private SettingsViewModel NewSettingsVm() => new(new PersistenceService(_dir), new FakeLibraryService(), new FakeHistoryLog());

    /// <summary>settings.json as a version before #326 wrote it: the switch alone, no new key.</summary>
    private async Task WriteOldSettingsAsync(bool upgradePlain)
    {
        await new PersistenceService(_dir).SaveSettingsAsync(new AppSettings { LyricsUpgradePlain = upgradePlain });
        var path = Path.Combine(_dir, "settings.json");
        var json = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        Assert.True(json.Remove("lyricsUpgradeLineSynced"));
        Assert.Equal(upgradePlain, (bool)json["lyricsUpgradePlain"]!);
        File.WriteAllText(path, json.ToJsonString());
    }

    [AvaloniaTheory]
    [InlineData(false, SettingsViewModel.LyricsUpgradeOff)]
    [InlineData(true, SettingsViewModel.LyricsUpgradeSynced)]
    public async Task OldSettings_KeepTheirMeaning(bool upgradePlain, string expected)
    {
        await WriteOldSettingsAsync(upgradePlain);

        var vm = NewSettingsVm();
        await vm.LoadAsync();

        Assert.Equal(expected, vm.SelectedLyricsUpgradeOption?.Value);
        Assert.Equal(upgradePlain, vm.LyricsUpgradePlain);
        Assert.False(vm.LyricsUpgradeLineSynced);
    }

    [AvaloniaFact]
    public async Task Choice_SavesBothSwitches_ReachesThePlayer_Reloads_AndResets()
    {
        var vm = NewSettingsVm();
        await vm.LoadAsync();
        var player = new PlayerViewModel(new FakeAudioPlayer(), new FakeLibraryService(), new TestPersistenceService(), new FakeAnimatedCoverService());
        vm.SetPlayer(player);
        Assert.Equal(SettingsViewModel.LyricsUpgradeOff, vm.SelectedLyricsUpgradeOption?.Value);
        Assert.Equal(new[] { "Off", "Synced", "WordSynced" }, vm.LyricsUpgradeOptions.Select(o => o.Value));
        Assert.Equal(new[] { Loc.T("Settings.LyricsUpgrade.Off"), Loc.T("Settings.LyricsUpgrade.Synced"), Loc.T("Settings.LyricsUpgrade.WordSynced") },
            vm.LyricsUpgradeOptions.Select(o => o.Label));

        vm.SelectedLyricsUpgradeOption = vm.LyricsUpgradeOptions.Single(o => o.Value == SettingsViewModel.LyricsUpgradeWordSynced);
        Assert.True(player.LyricsUpgradePlain);
        Assert.True(player.LyricsUpgradeLineSynced);
        await vm.SaveAsync();

        var reloaded = NewSettingsVm();
        await reloaded.LoadAsync();
        Assert.Equal(SettingsViewModel.LyricsUpgradeWordSynced, reloaded.SelectedLyricsUpgradeOption?.Value);
        Assert.True(reloaded.GetSettings().LyricsUpgradePlain);
        Assert.True(reloaded.GetSettings().LyricsUpgradeLineSynced);

        reloaded.SelectedLyricsUpgradeOption = reloaded.LyricsUpgradeOptions.Single(o => o.Value == SettingsViewModel.LyricsUpgradeSynced);
        Assert.Equal((true, false), (reloaded.LyricsUpgradePlain, reloaded.LyricsUpgradeLineSynced));
        reloaded.SelectedLyricsUpgradeOption = reloaded.LyricsUpgradeOptions.Single(o => o.Value == SettingsViewModel.LyricsUpgradeOff);
        Assert.Equal((false, false), (reloaded.LyricsUpgradePlain, reloaded.LyricsUpgradeLineSynced));

        reloaded.SelectedLyricsUpgradeOption = reloaded.LyricsUpgradeOptions.Single(o => o.Value == SettingsViewModel.LyricsUpgradeWordSynced);
        reloaded.ResetSettingsToDefaults(new AppSettings());
        Assert.Equal(SettingsViewModel.LyricsUpgradeOff, reloaded.SelectedLyricsUpgradeOption?.Value);
    }
}

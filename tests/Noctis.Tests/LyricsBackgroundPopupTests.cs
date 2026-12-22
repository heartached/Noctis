using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Track = Noctis.Models.Track;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Controls;
using Noctis.Helpers;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using SkiaSharp;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Discord 12-17 (Halil): the lyrics page's background was set in four places that silently
/// overrode each other (Background Color, the Lyrics Background Video picker, Settings › Lyrics ›
/// Flowing, Settings › Music videos › Behind lyrics), and Solid or Gradient stopped the motion
/// while its setting still looked on. Now one Lyrics Background pop-up (owner's design A): a top
/// line that says what the playing song shows and why, one exclusive Artwork | Solid | Gradient |
/// Video switch with that mode's options, opened from the island's menu and from Settings.
/// </summary>
public class LyricsBackgroundPopupTests : IDisposable
{
    private readonly ITestOutputHelper _o;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "NoctisTests", "lbgpop-" + Guid.NewGuid().ToString("N"));

    public LyricsBackgroundPopupTests(ITestOutputHelper o)
    {
        _o = o;
        Directory.CreateDirectory(_dir);
        Loc.Instance.SetCulture("en");
    }

    public void Dispose()
    {
        if (Dispatcher.UIThread.CheckAccess()) Loc.Instance.SetCulture("en");
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch { }
    }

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

    private sealed record Setup(PersistenceService Store, PlayerViewModel Player, SettingsViewModel Settings,
        LyricsViewModel Lyrics, LyricsBackgroundViewModel Model);

    /// <summary>The app's wiring: one settings.json for Settings and the lyrics page, the player
    /// driven by Settings, and the pop-up's model over all three.</summary>
    private async Task<Setup> MakeAsync(string? root = null)
    {
        var store = new PersistenceService(root ?? Path.Combine(_dir, "data-" + Guid.NewGuid().ToString("N")));
        var player = new PlayerViewModel(new FakeAudioPlayer(), new FakeLibraryService(), new TestPersistenceService(), new FakeAnimatedCoverService());
        var settings = new SettingsViewModel(store, new FakeLibraryService(), new FakeHistoryLog());
        settings.SetPlayer(player);
        await settings.LoadAsync();
        // Loading applies the saved language ("" = the system's): the texts below are English,
        // and no later test may inherit another language from here.
        Loc.Instance.SetCulture("en");
        var lyrics = new LyricsViewModel(player, new StubLrcLib(), new StubNetEase(), new StubMetadata(), store, new FakeLibraryService());
        await Pump(80); // the lyrics page reads its saved background
        return new Setup(store, player, settings, lyrics, new LyricsBackgroundViewModel(lyrics, player, settings));
    }

    private static async Task Pump(int ms)
    {
        var end = Environment.TickCount64 + ms;
        do
        {
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(8);
        } while (Environment.TickCount64 < end);
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task<bool> Until(Func<bool> condition, int ms = 3000)
    {
        var end = Environment.TickCount64 + ms;
        while (Environment.TickCount64 < end)
        {
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            if (condition()) return true;
            await Task.Delay(8);
        }
        Dispatcher.UIThread.RunJobs();
        return condition();
    }

    private string Clip(string name)
    {
        var path = Path.Combine(_dir, name + ".mp4");
        File.WriteAllBytes(path, new byte[] { 1, 2, 3, 4 });
        return path;
    }

    private static Track Song(string title, Guid? albumId = null) =>
        new() { Id = Guid.NewGuid(), AlbumId = albumId ?? Guid.NewGuid(), Title = title, Artist = "Artist", Album = title + " album" };

    private static string Choice(string mode, string detail) => Loc.T("LyricsBg.ModeWithDetail", Loc.T(mode), detail);

    private static void EnsureAppStyles()
    {
        var app = Application.Current!;
        if (!app.Resources.TryGetResource("HeartFillIcon", null, out _))
        {
            app.Resources["InterSemiBold"] = FontFamily.Default;
            app.Resources.MergedDictionaries.Add(new ResourceInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Icons.axaml") });
            app.Styles.Add(new StyleInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Styles.axaml") });
        }
        if (!app.Resources.TryGetResource("WarningTextBrush", ThemeVariant.Dark, out _))
            app.Resources.MergedDictionaries.Add(new ResourceInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/StatusBrushes.axaml") });
    }

    private static T Named<T>(Visual root, string name) where T : Control
        => root.GetVisualDescendants().OfType<T>().Single(c => c.Name == name);

    // ── The top line ──

    /// <summary>Every case the top line names: nothing playing, the choice, the song's own video,
    /// its album's, the default video (the choice), a music video behind the lyrics (with the way
    /// back into the cover) and one streamed from YouTube. Each that covers the choice says so
    /// and names what other songs show.</summary>
    [AvaloniaFact]
    public async Task TopLine_SaysWhatThePlayingSongShows_InEveryCase()
    {
        var s = await MakeAsync();
        var m = s.Model;

        Assert.Null(s.Player.CurrentTrack);
        Assert.Equal(LyricsBackgroundShown.NothingPlaying, m.Shown);
        Assert.Equal(Loc.T("LyricsBg.NothingPlaying"), m.StatusTitle);
        var still = Choice("Lyrics.Artwork", Loc.T("LyricsBg.Still"));
        Assert.Equal(still, m.ChoiceText);
        Assert.Equal(Loc.T("LyricsBg.NothingPlayingDetail", still), m.StatusDetail);

        // The choice: Artwork with Drift.
        s.Settings.SelectedFlowingOption = s.Settings.FlowingOptions.First(o => o.Key == FlowingStyles.Drift);
        var drift = Choice("Lyrics.Artwork", Loc.T("Settings.FlowingDrift"));
        var plain = Song("Plain");
        s.Player.CurrentTrack = plain;
        Assert.Equal(LyricsBackgroundShown.Choice, m.Shown);
        Assert.Equal(Loc.T("LyricsBg.ShowingNow", drift), m.StatusTitle);
        Assert.Equal(Loc.T("LyricsBg.ShowingNowDetail"), m.StatusDetail);
        Assert.False(m.StatusCoversChoice);
        Assert.False(m.CanRemoveOverride);
        Assert.Equal(drift, s.Settings.LyricsBackgroundSummary); // the Settings row reads it

        // The song's own video covers it: said, with Remove.
        var own = Song("Own");
        await s.Settings.SetLyricsBackgroundOverrideAsync(LyricsBackgroundOverrides.KeyForTrack(own), Clip("own"));
        s.Player.CurrentTrack = own;
        await s.Player.OwnLyricsVideoProbe;
        Assert.True(await Until(() => m.Shown == LyricsBackgroundShown.SongVideo));
        Assert.Equal(Loc.T("LyricsBg.SongVideo"), m.StatusTitle);
        Assert.Equal(Loc.T("LyricsBg.CoversChoice", drift), m.StatusDetail);
        Assert.True(m.StatusCoversChoice && m.CanRemoveOverride && m.StatusGlyphIsVideo);

        // Its album's video.
        var albumId = Guid.NewGuid();
        await s.Settings.SetLyricsBackgroundOverrideAsync(LyricsBackgroundOverrides.KeyForAlbumId(albumId), Clip("album"));
        s.Player.CurrentTrack = Song("On the album", albumId);
        Assert.Equal(LyricsBackgroundShown.AlbumVideo, m.Shown);
        Assert.Equal(Loc.T("LyricsBg.AlbumVideo"), m.StatusTitle);
        Assert.True(m.StatusCoversChoice && m.CanRemoveOverride);

        // The default video is the choice (Video); a song's own still covers it.
        await s.Settings.SetLyricsBackgroundMediaAsync(Clip("default"));
        s.Player.CurrentTrack = plain;
        Assert.Equal(LyricsBackgroundMode.Video, m.ActiveMode);
        Assert.Equal(LyricsBackgroundShown.Choice, m.Shown);
        Assert.Equal(Loc.T("LyricsBg.ShowingNow", Loc.T("LyricsBg.Video")), m.StatusTitle);
        s.Player.CurrentTrack = own;
        await s.Player.OwnLyricsVideoProbe;
        Assert.True(await Until(() => m.Shown == LyricsBackgroundShown.SongVideo));
        Assert.Equal(Loc.T("LyricsBg.CoversChoice", Loc.T("LyricsBg.Video")), m.StatusDetail);

        // A music video behind the lyrics (Settings: Behind lyrics): In Cover puts it back.
        s.Player.CurrentTrack = plain;
        s.Settings.MusicVideoAsBackground = true;
        s.Player.CurrentMusicVideoPath = Clip("music video");
        Assert.Equal(LyricsBackgroundShown.MusicVideo, m.Shown);
        Assert.Equal(Loc.T("LyricsBg.MusicVideoBehind"), m.StatusTitle);
        Assert.True(m.CanPutMusicVideoInCover);
        Assert.False(m.CanRemoveOverride);
        m.PutMusicVideoInCoverCommand.Execute(null);
        Assert.False(s.Settings.MusicVideoAsBackground);
        Assert.False(m.MusicVideoBehindLyrics);
        Assert.Equal(LyricsBackgroundShown.Choice, m.Shown);

        // One from YouTube always plays behind the lyrics: no In Cover to offer.
        s.Player.CurrentMusicVideoPath = Clip("stream");
        s.Player.IsStreamingMusicVideo = true;
        Assert.True(await Until(() => m.Shown == LyricsBackgroundShown.StreamedMusicVideo));
        Assert.Equal(Loc.T("LyricsBg.StreamBehind"), m.StatusTitle);
        Assert.False(m.CanPutMusicVideoInCover);
        Assert.True(m.StatusCoversChoice);
        m.Dispose();
    }

    /// <summary>Remove takes away the override shown (the song's), nothing else: the album's
    /// stays, the user's own file stays, and the line goes back to the choice.</summary>
    [AvaloniaFact]
    public async Task Remove_DropsThatOverrideOnly()
    {
        var s = await MakeAsync();
        var albumId = Guid.NewGuid();
        var own = Song("Own", albumId);
        var source = Clip("mine");
        var songKey = LyricsBackgroundOverrides.KeyForTrack(own);
        var albumKey = LyricsBackgroundOverrides.KeyForAlbumId(albumId);
        await s.Settings.SetLyricsBackgroundOverrideAsync(songKey, source);
        await s.Settings.SetLyricsBackgroundOverrideAsync(albumKey, Clip("album"));
        s.Player.CurrentTrack = own;
        await s.Player.OwnLyricsVideoProbe;
        Assert.True(await Until(() => s.Model.Shown == LyricsBackgroundShown.SongVideo));

        s.Model.RemoveOverrideCommand.Execute(null);
        Assert.False(s.Settings.HasLyricsBackgroundOverride(songKey));
        Assert.True(s.Settings.HasLyricsBackgroundOverride(albumKey));
        Assert.True(File.Exists(source));
        // The album's is what the song shows now, removable in turn.
        Assert.Equal(LyricsBackgroundShown.AlbumVideo, s.Model.Shown);
        s.Model.RemoveOverrideCommand.Execute(null);
        Assert.False(s.Settings.HasLyricsBackgroundOverride(albumKey));
        Assert.Equal(LyricsBackgroundShown.Choice, s.Model.Shown);
        Assert.False(s.Model.CanRemoveOverride);
    }

    /// <summary>The open pop-up follows the song: its top line changes with the track, with no
    /// reopening, and the Remove button comes and goes with the song's own video.</summary>
    [AvaloniaFact]
    public async Task OpenPopup_FollowsSongChanges()
    {
        EnsureAppStyles();
        var s = await MakeAsync();
        var own = Song("Own");
        await s.Settings.SetLyricsBackgroundOverrideAsync(LyricsBackgroundOverrides.KeyForTrack(own), Clip("own"));
        s.Player.CurrentTrack = Song("Plain");
        var dialog = new LyricsBackgroundColorDialog { DataContext = s.Model, Width = 1000, Height = 800 };
        dialog.Show();
        try
        {
            var title = Named<TextBlock>(dialog, "StatusTitleText");
            var remove = Named<Button>(dialog, "RemoveOverrideButton");
            Assert.True(await Until(() => title.Text == Loc.T("LyricsBg.ShowingNow", s.Model.ChoiceText)));
            Assert.False(remove.IsVisible);
            Assert.False(Named<Border>(dialog, "StatusTint").IsVisible);

            s.Player.CurrentTrack = own;
            await s.Player.OwnLyricsVideoProbe;
            Assert.True(await Until(() => title.Text == Loc.T("LyricsBg.SongVideo")));
            Assert.True(remove.IsVisible);
            Assert.True(Named<Border>(dialog, "StatusTint").IsVisible);

            s.Player.CurrentTrack = null;
            Assert.True(await Until(() => title.Text == Loc.T("LyricsBg.NothingPlaying")));
            Assert.False(remove.IsVisible);
        }
        finally { dialog.Close(); await Pump(250); }
    }

    // ── The switch ──

    /// <summary>Leaving Video stops the default clip but keeps its file and its path, so coming
    /// back restores it; per-song clips are not touched; the choice is saved and a restart opens
    /// in it. Artwork / Solid / Gradient run the lyrics page's own commands, as before.</summary>
    [AvaloniaFact]
    public async Task SwitchingModes_BothWays_RemembersTheVideo()
    {
        var root = Path.Combine(_dir, "data-switch");
        var s = await MakeAsync(root);
        var m = s.Model;
        var plain = Song("Plain");
        var own = Song("Own");
        await s.Settings.SetLyricsBackgroundOverrideAsync(LyricsBackgroundOverrides.KeyForTrack(own), Clip("own"));
        s.Player.CurrentTrack = plain;

        await s.Settings.SetLyricsBackgroundMediaAsync(Clip("default"));
        var stored = s.Settings.LyricsBackgroundMediaPath;
        Assert.Equal(LyricsBackgroundMode.Video, m.ActiveMode);
        Assert.Equal(stored, s.Player.LyricsBackgroundMediaPath);

        await m.SelectModeCommand.ExecuteAsync("Solid");
        Assert.Equal(LyricsBackgroundMode.Solid, m.ActiveMode);
        Assert.True(m.IsShownSolid);
        Assert.True(s.Lyrics.IsColorModeSolid);
        Assert.False(s.Settings.LyricsBackgroundMediaOn);
        Assert.Equal(stored, s.Settings.LyricsBackgroundMediaPath);   // remembered
        Assert.True(File.Exists(stored));                                // the copy stays
        Assert.Equal(string.Empty, s.Player.LyricsBackgroundMediaPath);  // the default no longer plays
        Assert.False(s.Player.HasVideoBehindLyrics);
        // A song with its own clip keeps it.
        s.Player.CurrentTrack = own;
        await s.Player.OwnLyricsVideoProbe;
        Assert.True(await Until(() => m.Shown == LyricsBackgroundShown.SongVideo));
        Assert.Equal(Loc.T("LyricsBg.CoversChoice", m.ChoiceText), m.StatusDetail);
        s.Player.CurrentTrack = plain;

        await m.SelectModeCommand.ExecuteAsync("Video");
        Assert.Equal(LyricsBackgroundMode.Video, m.ActiveMode);
        Assert.True(s.Settings.LyricsBackgroundMediaOn);
        Assert.Equal(stored, s.Player.LyricsBackgroundMediaPath);
        Assert.True(s.Lyrics.IsColorModeSolid); // the colour mode under it is kept

        await m.SelectModeCommand.ExecuteAsync("Gradient");
        Assert.True(s.Lyrics.IsColorModeGradient);
        await m.SelectModeCommand.ExecuteAsync("Artwork");
        Assert.Equal(LyricsBackgroundMode.Artwork, m.ActiveMode);
        Assert.True(s.Lyrics.IsColorModeArtwork);
        Assert.Equal(string.Empty, s.Player.LyricsBackgroundMediaPath);

        // Saved: a restart opens on Artwork, the video still remembered.
        await s.Settings.SaveAsync();
        await Pump(100);
        m.Dispose();
        var again = await MakeAsync(root);
        Assert.Equal(LyricsBackgroundMode.Artwork, again.Model.ActiveMode);
        Assert.True(again.Settings.HasLyricsBackgroundMedia);
        Assert.False(again.Settings.LyricsBackgroundMediaOn);
        await again.Model.SelectModeCommand.ExecuteAsync("Video");
        Assert.Equal(LyricsBackgroundMode.Video, again.Model.ActiveMode);
        again.Model.Dispose();
    }

    /// <summary>Video with no default clip yet: the Video tab shows (Choose video) while the page
    /// keeps showing what it showed, never a blank page. The tab alone never opens the file
    /// picker (owner 12-18: it "automatically clicks and opens the Choose Video button"); Choose
    /// does. Cancelled, nothing changes; chosen, Video is on. Removing the clip falls back the
    /// same way.</summary>
    [AvaloniaFact]
    public async Task Video_WithoutAClip_OffersChoose_AndNeverLeavesTheBackgroundBlank()
    {
        var s = await MakeAsync();
        var m = s.Model;
        s.Player.CurrentTrack = Song("Plain");
        await m.SelectModeCommand.ExecuteAsync("Gradient");
        var asked = 0;
        string? answer = null;
        m.PickFile = () => { asked++; return Task.FromResult(answer); };

        await m.SelectModeCommand.ExecuteAsync("Video");
        Assert.Equal(0, asked);                                        // the tab is not Choose
        Assert.True(m.IsShownVideo);                                   // the tab, to choose one
        Assert.False(m.HasDefaultVideo);
        Assert.Equal(LyricsBackgroundMode.Gradient, m.ActiveMode);     // what the page shows
        Assert.True(s.Lyrics.IsColorModeGradient);
        Assert.Equal(string.Empty, s.Player.LyricsBackgroundMediaPath);
        Assert.Equal(Loc.T("LyricsBg.ShowingNow", Choice("Lyrics.Gradient", Loc.T("LyricsBg.Auto"))), m.StatusTitle);

        await m.ChooseDefaultVideoCommand.ExecuteAsync(null);          // Choose, cancelled
        Assert.Equal(1, asked);
        Assert.True(m.IsShownVideo);
        Assert.Equal(LyricsBackgroundMode.Gradient, m.ActiveMode);

        answer = Clip("picked");
        await m.ChooseDefaultVideoCommand.ExecuteAsync(null);
        Assert.Equal(2, asked);
        Assert.Equal(LyricsBackgroundMode.Video, m.ActiveMode);
        Assert.True(m.HasDefaultVideo);
        Assert.False(string.IsNullOrEmpty(m.DefaultVideoInfo));
        Assert.Equal(s.Settings.LyricsBackgroundMediaPath, s.Player.LyricsBackgroundMediaPath);

        m.RemoveDefaultVideoCommand.Execute(null);
        Assert.False(s.Settings.HasLyricsBackgroundMedia);
        Assert.Equal(LyricsBackgroundMode.Gradient, m.ActiveMode);
        Assert.True(m.IsShownVideo); // Choose is offered again
        Assert.Equal(string.Empty, s.Player.LyricsBackgroundMediaPath);

        await m.SelectModeCommand.ExecuteAsync("Solid");
        Assert.True(m.IsShownSolid);
        Assert.False(m.IsShownVideo);
    }

    /// <summary>In Cover | Behind Lyrics is the Music videos setting itself (Settings keeps its
    /// own switch for it): either side moves the other.</summary>
    [AvaloniaFact]
    public async Task MusicVideoPlace_IsTheSettingsSwitch()
    {
        var s = await MakeAsync();
        Assert.True(s.Model.MusicVideoInCover);
        s.Model.MusicVideoBehindLyrics = true;
        Assert.True(s.Settings.MusicVideoAsBackground);
        Assert.True(s.Player.MusicVideoAsBackground);
        s.Settings.MusicVideoAsBackground = false;
        Assert.True(s.Model.MusicVideoInCover);
        Assert.False(s.Model.MusicVideoBehindLyrics);
    }

    // ── Existing settings ──

    /// <summary>No existing user's background changes on update: a settings file from before the
    /// pop-up (no LyricsBackgroundMediaOn) opens in the mode the user really sees.</summary>
    [AvaloniaTheory]
    [InlineData("video-over-artwork", true, true, false, "", "Video")]
    [InlineData("video-over-solid", true, false, false, "#1A1A2E", "Video")]
    [InlineData("solid", false, false, false, "#1A1A2E", "Solid")]
    [InlineData("gradient", false, false, true, "", "Gradient")]
    [InlineData("artwork-kawarp", false, true, false, "", "Artwork")]
    [InlineData("artwork-still", false, true, false, "", "Artwork")]
    public async Task OlderSettings_OpenInTheModeTheUserSees(string name, bool video, bool artwork, bool gradient, string hex, string expected)
    {
        var root = Path.Combine(_dir, "old-" + name);
        Directory.CreateDirectory(Path.Combine(root, "lyrics_background"));
        var clip = Path.Combine(root, "lyrics_background", "background.mp4");
        File.WriteAllBytes(clip, new byte[] { 1, 2, 3 });
        var old = new AppSettings
        {
            LyricsBackgroundMediaPath = video ? clip : "",
            LyricsShowArtworkBackground = artwork,
            LyricsBackgroundGradient = gradient,
            LyricsBackgroundColorHex = hex,
            LyricsFlowingLightEnabled = name == "artwork-kawarp",
            LyricsFlowingStyle = name == "artwork-kawarp" ? FlowingStyles.Kawarp : FlowingStyles.Drift,
        };
        await new PersistenceService(root).SaveSettingsAsync(old);
        // As written before the pop-up: no LyricsBackgroundMediaOn at all.
        var path = Path.Combine(root, "settings.json");
        var json = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
        Assert.True(json.Remove("lyricsBackgroundMediaOn"));
        await File.WriteAllTextAsync(path, json.ToJsonString());

        var s = await MakeAsync(root);
        Assert.Equal(Enum.Parse<LyricsBackgroundMode>(expected), s.Model.ActiveMode);
        Assert.True(s.Model.ShownMode == s.Model.ActiveMode);
        if (video) Assert.Equal(clip, s.Settings.LyricsBackgroundMediaPath);
        if (name == "artwork-kawarp") Assert.Equal(Choice("Lyrics.Artwork", Loc.T("Settings.FlowingKawarp")), s.Model.ChoiceText);
        if (name == "artwork-still") Assert.Equal(Choice("Lyrics.Artwork", Loc.T("LyricsBg.Still")), s.Model.ChoiceText);
        s.Model.Dispose();
    }

    /// <summary>Settings › Reset: Artwork, Still, the video mode back on for the next clip chosen
    /// (and no clip), as a fresh install.</summary>
    [AvaloniaFact]
    public async Task Reset_PutsItBackToAFreshInstall()
    {
        var s = await MakeAsync();
        s.Player.CurrentTrack = Song("Plain");
        await s.Settings.SetLyricsBackgroundMediaAsync(Clip("default"));
        await s.Model.SelectModeCommand.ExecuteAsync("Solid");
        s.Settings.SelectedFlowingOption = s.Settings.FlowingOptions.First(o => o.Key == FlowingStyles.Kawarp);
        Assert.False(s.Settings.LyricsBackgroundMediaOn);

        // ConfirmResetLibrary's settings half, and what MainWindowViewModel does on SettingsReset.
        var defaults = s.Settings.CreateResetSettings();
        await s.Settings.WriteDefaultSettingsAsync(defaults);
        s.Settings.ResetSettingsToDefaults(defaults);
        s.Lyrics.ResetBackgroundToDefault();

        var fresh = new AppSettings();
        Assert.Equal(fresh.LyricsBackgroundMediaOn, s.Settings.LyricsBackgroundMediaOn);
        Assert.False(s.Settings.HasLyricsBackgroundMedia);
        Assert.Equal(LyricsBackgroundMode.Artwork, s.Model.ActiveMode);
        Assert.Equal(Choice("Lyrics.Artwork", Loc.T("LyricsBg.Still")), s.Model.ChoiceText);
        Assert.Equal(s.Model.ChoiceText, s.Settings.LyricsBackgroundSummary);
    }

    /// <summary>Export / Import: the video mode stays with the clip it describes, on this
    /// computer (the clip's path never travels either).</summary>
    // On the UI thread like the rest of the class: the constructor switches the language.
    [AvaloniaFact]
    public void VideoMode_StaysOnThisComputer_WithItsClip()
    {
        Assert.Contains(nameof(AppSettings.LyricsBackgroundMediaPath), SettingsTransfer.KeptOnThisComputer);
        Assert.Contains(nameof(AppSettings.LyricsBackgroundMediaOn), SettingsTransfer.KeptOnThisComputer);
        Assert.True(new AppSettings().LyricsBackgroundMediaOn);
    }

    // ── Settings ──

    /// <summary>Settings › Lyrics › Lyrics background is one row with the current choice and a
    /// Modify button, plus the rows that are not about the choice; search still finds every
    /// old option by its name there, and Enter on such a search opens the pop-up (not on the
    /// card's own rows).</summary>
    [AvaloniaFact]
    public async Task Settings_OneRow_AndSearchFindsEveryOldOption()
    {
        EnsureAppStyles();
        var s = await MakeAsync();
        var keep = SettingsView.WarmUpEnabled;
        SettingsView.WarmUpEnabled = false;
        var win = new Window { Width = 1000, Height = 900 };
        try
        {
            var view = new SettingsView { DataContext = s.Settings };
            win.Content = view;
            win.Show();
            // Layout B (owner 12-19): the card is on the Lyrics tab's Background sub-tab.
            s.Settings.ShowSettingsTab(SettingsViewModel.TabLyrics, SettingsViewModel.SubLyricsBackground);
            await Pump(50);

            var card = view.FindControl<Border>("LyricsBackgroundCard")!;
            Assert.Equal(s.Model.ChoiceText, view.FindControl<TextBlock>("LyricsBackgroundChoiceText")!.Text);
            Assert.True(view.FindControl<Button>("LyricsBackgroundButton")!.IsEffectivelyVisible);
            // The choice's old rows are gone from the page: no flowing drop-down, no video row.
            Assert.DoesNotContain(card.GetLogicalDescendants().OfType<ComboBox>(), c => c.IsEffectivelyVisible);
            Assert.DoesNotContain(card.GetLogicalDescendants().OfType<Slider>(), c => c.IsEffectivelyVisible);
            Assert.Null(view.FindControl<Button>("LyricsBackgroundVideoButton"));
            Assert.Null(view.FindControl<Button>("LyricsBackgroundColorButton"));
            Assert.False(view.FindControl<StackPanel>("LyricsBackgroundSearchBody")!.IsVisible);
            var shown = card.GetLogicalDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text).ToList();
            Assert.Contains(Loc.T("LyricsBg.Title"), shown);
            Assert.Contains(Loc.T("Settings.LyricsBackgroundBehindSidebar"), shown);
            Assert.Contains(Loc.T("Settings.LyricsPanelPlainBackground"), shown);
            Assert.DoesNotContain(Loc.T("Settings.FlowingLyricsBackground"), shown);
            Assert.DoesNotContain(Loc.T("Settings.PauseVideoWithPlayback"), shown);

            var box = view.FindControl<TextBox>("SettingsSearchBox")!;
            foreach (var key in new[]
                     {
                         "PlaybackBar.BackgroundColor", "Settings.FlowingLyricsBackground", "Settings.LyricsBackgroundVideo",
                         "Settings.PauseVideoWithPlayback", "Settings.PreloadVideoIntoMemory", "Settings.DriftMovement",
                         "Settings.DriftSaturation", "Settings.DriftBlur", "Settings.KawarpWarp", "Settings.KawarpBlur",
                         "Settings.FlowingKawarp", "Lyrics.Gradient", "LyricsBg.Title", "LyricsBg.Motion",
                     })
            {
                var query = Loc.T(key);
                box.Text = query;
                view.ApplySearchForTests();
                var hits = view.SearchIndexForTests!.Query(query);
                var hit = hits.FirstOrDefault(h => ReferenceEquals(h.Card, card));
                Assert.True(hit is not null, $"\"{query}\" ({key}) no longer finds the Lyrics background card");
                Assert.Equal(SettingsViewModel.TabLyrics, hit!.Tab);
                Assert.False(card.Classes.Contains(SettingsSearchIndex.HiddenClass));
                Assert.True(view.LyricsBackgroundSearchOpensPopup(hit, query), $"Enter on \"{query}\" would not open the pop-up");
            }
            // The card's own rows: found, but Enter does not open the pop-up for them.
            var sidebar = Loc.T("Settings.LyricsBackgroundBehindSidebar");
            box.Text = sidebar;
            view.ApplySearchForTests();
            var own = view.SearchIndexForTests!.Query(sidebar).First(h => ReferenceEquals(h.Card, card));
            Assert.False(view.LyricsBackgroundSearchOpensPopup(own, sidebar));
            box.Text = string.Empty;
            view.ApplySearchForTests();
        }
        finally
        {
            win.Close();
            SettingsView.WarmUpEnabled = keep;
            s.Model.Dispose();
        }
    }

    // ── The pop-up ──

    /// <summary>Artwork's Motion lists Still, then every style the flowing drop-down offered, and
    /// shows that style's knobs with their reset pills (at a fresh install's values, hidden);
    /// Solid and Gradient say that motion rests there; Video holds the default clip, the two
    /// video switches, where music videos play and the songs and albums with their own.</summary>
    [AvaloniaFact]
    public async Task Popup_HoldsEachModesOptions()
    {
        EnsureAppStyles();
        var s = await MakeAsync();
        var dialog = new LyricsBackgroundColorDialog { DataContext = s.Model, Width = 1000, Height = 1000 };
        dialog.Show();
        try
        {
            await Pump(100);
            var combo = Named<ComboBox>(dialog, "MotionCombo");
            Assert.Same(s.Settings.FlowingOptions, combo.ItemsSource);
            Assert.Equal(new[] { SettingsViewModel.FlowingOff, FlowingStyles.Drift, FlowingStyles.DriftCalm, FlowingStyles.Kawarp, FlowingStyles.KawarpCalm },
                s.Settings.FlowingOptions.Take(5).Select(o => o.Key));
            Assert.Equal(Loc.T("LyricsBg.Still"), s.Settings.FlowingOptions[0].Label);
            Assert.Equal(Loc.T("LyricsBg.Still"), ((SettingsViewModel.FlowingOption)combo.SelectedItem!).Label);

            combo.SelectedItem = s.Settings.FlowingOptions.First(o => o.Key == FlowingStyles.Drift);
            Assert.True(s.Settings.LyricsFlowingLightEnabled);
            Assert.True(await Until(() => Named<CollapsibleContent>(dialog, "DriftKnobs").IsOpen));
            Assert.False(Named<CollapsibleContent>(dialog, "KawarpKnobs").IsOpen);
            combo.SelectedItem = s.Settings.FlowingOptions.First(o => o.Key == FlowingStyles.Kawarp);
            Assert.True(await Until(() => Named<CollapsibleContent>(dialog, "KawarpKnobs").IsOpen));
            await Pump(400);
            var pills = dialog.GetLogicalDescendants().OfType<SettingResetButton>().ToList();
            Assert.Equal(5, pills.Count);
            Assert.All(pills, p => Assert.False(p.IsCustom, $"{p.Value} is not the pill's default {p.DefaultValue}"));
            // A pill writes its knob's default back.
            s.Settings.LyricsKawarpWarp = 2.4;
            var warp = pills.Single(p => (p.Parent as Panel)!.Children.OfType<Slider>().Any(sl =>
                Avalonia.Automation.AutomationProperties.GetName(sl) == Loc.T("Settings.KawarpWarp")));
            await Pump(30);
            Assert.True(warp.IsCustom);
            warp.Reset();
            Assert.Equal(new AppSettings().LyricsKawarpWarp, s.Settings.LyricsKawarpWarp, 3);

            await s.Model.SelectModeCommand.ExecuteAsync("Solid");
            Assert.True(await Until(() => Named<StackPanel>(dialog, "SolidPanel").IsEffectivelyVisible));
            Assert.Contains(Named<StackPanel>(dialog, "SolidPanel").GetLogicalDescendants().OfType<TextBlock>(),
                t => t.Text == Loc.T("LyricsBg.MotionRests"));
            Assert.True(s.Settings.LyricsFlowingLightEnabled); // kept for Artwork, resting

            s.Model.PickFile = () => Task.FromResult<string?>(null);
            await s.Model.SelectModeCommand.ExecuteAsync("Video");
            Assert.True(await Until(() => Named<StackPanel>(dialog, "VideoPanel").IsEffectivelyVisible));
            Assert.True(Named<RadioButton>(dialog, "VideoSegment").IsChecked);
            Assert.True(Named<Button>(dialog, "ChooseDefaultVideoButton").IsEffectivelyVisible);
            Assert.False(Named<Button>(dialog, "RemoveDefaultVideoButton").IsEffectivelyVisible);
            Assert.True(Named<TextBlock>(dialog, "NoDefaultVideoText").IsEffectivelyVisible);
            Assert.True(Named<RadioButton>(dialog, "InCoverSegment").IsChecked);
            Assert.Equal(Loc.T("LyricsBg.OwnVideosNone"), Named<TextBlock>(dialog, "OwnVideosLine").Text);
            var video = Named<StackPanel>(dialog, "VideoPanel").GetLogicalDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
            foreach (var key in new[] { "Settings.PauseVideoWithPlayback", "Settings.PreloadVideoIntoMemory", "LyricsBg.MusicVideos", "LyricsBg.OwnVideos" })
                Assert.Contains(Loc.T(key), video);

            Named<LottieToggle>(dialog, "PreloadToggle").IsChecked = true;
            Assert.True(s.Settings.LyricsBackgroundPreloadsVideo);
            Named<RadioButton>(dialog, "BehindLyricsSegment").IsChecked = true;
            Assert.True(s.Settings.MusicVideoAsBackground);

            s.Model.PickFile = () => Task.FromResult<string?>(Clip("picked"));
            await s.Model.ChooseDefaultVideoCommand.ExecuteAsync(null);
            Assert.True(await Until(() => Named<Button>(dialog, "RemoveDefaultVideoButton").IsEffectivelyVisible));
            Assert.True(Named<Button>(dialog, "ChangeDefaultVideoButton").IsEffectivelyVisible);
            Assert.False(Named<Button>(dialog, "ChooseDefaultVideoButton").IsEffectivelyVisible);
            Assert.True(Named<RadioButton>(dialog, "VideoSegment").IsChecked);
        }
        finally { dialog.Close(); await Pump(250); }
    }

    /// <summary>Owner 12-18: "when i click to the Video tab it automatically clicks and opens the
    /// Choose Video button". A click on the Video tab (no default clip yet) only switches the
    /// tab: Choose video is offered and the page keeps its colour mode; the file picker opens
    /// from the Choose video button alone.</summary>
    [AvaloniaFact]
    public async Task VideoTab_Click_OnlySwitchesTheTab_ChooseOpensThePicker()
    {
        EnsureAppStyles();
        var s = await MakeAsync();
        s.Player.CurrentTrack = Song("Plain");
        await s.Model.SelectModeCommand.ExecuteAsync("Gradient");
        var dialog = new LyricsBackgroundColorDialog { DataContext = s.Model, Width = 1280, Height = 900 };
        dialog.Show();
        try
        {
            await Pump(400);
            var asked = 0;
            s.Model.PickFile = () => { asked++; return Task.FromResult<string?>(null); };

            SegmentedPill.Click(dialog, Named<RadioButton>(dialog, "VideoSegment"));
            Assert.True(await Until(() => Named<StackPanel>(dialog, "VideoPanel").IsEffectivelyVisible));
            await Pump(300);
            Assert.Equal(0, asked);
            Assert.True(Named<RadioButton>(dialog, "VideoSegment").IsChecked);
            Assert.True(Named<Button>(dialog, "ChooseDefaultVideoButton").IsEffectivelyVisible);
            Assert.True(Named<TextBlock>(dialog, "NoDefaultVideoText").IsEffectivelyVisible);
            Assert.Equal(LyricsBackgroundMode.Gradient, s.Model.ActiveMode);   // what the page shows
            Assert.True(s.Lyrics.IsColorModeGradient);

            SegmentedPill.Click(dialog, Named<Button>(dialog, "ChooseDefaultVideoButton"));
            Assert.True(await Until(() => asked == 1));
            Assert.True(Named<RadioButton>(dialog, "VideoSegment").IsChecked);  // cancelled: still on Video
        }
        finally { dialog.Close(); await Pump(250); }
    }

    /// <summary>Owner 12-18: In Cover | Behind Lyrics is the artist page's switch: the white pill
    /// slides to a click and follows the setting changed elsewhere (Settings › Music videos);
    /// either side still sets it. The mode row takes the same pill colours on its own slide.</summary>
    [AvaloniaFact]
    public async Task MusicVideoPlace_TheSlidingPill_FollowsClicksAndTheSetting()
    {
        EnsureAppStyles();
        var s = await MakeAsync();
        s.Model.PickFile = () => Task.FromResult<string?>(null);
        await s.Model.SelectModeCommand.ExecuteAsync("Video");
        var dialog = new LyricsBackgroundColorDialog { DataContext = s.Model, Width = 1280, Height = 900, RequestedThemeVariant = ThemeVariant.Dark };
        dialog.Show();
        try
        {
            await Pump(400);
            var inCover = Named<RadioButton>(dialog, "InCoverSegment");
            var behind = Named<RadioButton>(dialog, "BehindLyricsSegment");
            SegmentedPill.AssertSharedLook(inCover);
            Assert.True(SegmentedPill.RestsOn(inCover));                       // in place on first show
            SegmentedPill.AssertThemeColours(dialog, inCover);

            SegmentedPill.AssertSlides(inCover, behind, () => SegmentedPill.Click(dialog, behind));
            Assert.True(s.Settings.MusicVideoAsBackground);
            SegmentedPill.AssertSlides(behind, inCover, () => s.Settings.MusicVideoAsBackground = false);
            Assert.True(inCover.IsChecked);

            // The mode row: the same pill and label colours.
            Assert.True(dialog.TryFindResource("SystemControlForegroundBaseHighBrush", dialog.ActualThemeVariant, out var text));
            Assert.Equal(((ISolidColorBrush)text!).Color, ((ISolidColorBrush)Named<Border>(dialog, "SegIndicator").Background!).Color);
            Assert.Equal(((ISolidColorBrush)SegmentedPill.StripOf(inCover).IndicatorBrush!).Color,
                ((ISolidColorBrush)Named<Border>(dialog, "SegIndicator").Background!).Color);
            Assert.True(await Until(() => Named<RadioButton>(dialog, "VideoSegment").Foreground is ISolidColorBrush f
                && inCover.Foreground is ISolidColorBrush g && f.Color == g.Color));
        }
        finally { dialog.Close(); await Pump(250); }
    }

    /// <summary>Owner 12-18: "on the artwork tab remove that empty space at the bottom and
    /// instead add a clean/smooth animation that opens and closes it when swapping tabs". The
    /// body is as tall as the mode's choices; on a switch its height glides through the heights
    /// between, with no scroll bar on the way, and ends at the new mode's own height.</summary>
    [AvaloniaFact]
    public async Task SwitchingModes_TheBodyGlidesToTheModesOwnHeight()
    {
        EnsureAppStyles();
        var s = await MakeAsync();
        s.Model.PickFile = () => Task.FromResult<string?>(null);
        var dialog = new LyricsBackgroundColorDialog { DataContext = s.Model, Width = 1280, Height = 900 };
        dialog.Show();
        try
        {
            await Pump(400);
            var body = Named<Panel>(dialog, "ModeBody");
            var artwork = Named<StackPanel>(dialog, "ArtworkPanel");
            var video = Named<StackPanel>(dialog, "VideoPanel");
            var scroller = Named<ScrollViewer>(dialog, "BodyScroller");
            Assert.True(artwork.IsEffectivelyVisible);
            // No room kept for a taller mode under Artwork's one row.
            Assert.Equal(artwork.Bounds.Height, body.Bounds.Height, 1);
            Assert.True(body.Bounds.Height < 120, $"Artwork's body is {body.Bounds.Height} tall");

            async Task Glide(string mode, StackPanel panel)
            {
                var from = body.Bounds.Height;
                var heights = new List<double>();
                var bar = false;
                await s.Model.SelectModeCommand.ExecuteAsync(mode);
                Assert.True(await Until(() =>
                {
                    heights.Add(body.Bounds.Height);
                    bar |= scroller.Extent.Height > scroller.Viewport.Height + 0.5;
                    return panel.IsEffectivelyVisible && double.IsNaN(body.Height) && Math.Abs(body.Bounds.Height - panel.Bounds.Height) < 0.5;
                }), $"{mode}: the body ended {body.Bounds.Height} tall, its choices {panel.Bounds.Height}");
                var to = body.Bounds.Height;
                _o.WriteLine($"{mode}: {from:0.#} -> {to:0.#} via {string.Join(", ", heights.Distinct().Select(h => h.ToString("0.#")))}");
                Assert.True(heights.Any(h => h > Math.Min(from, to) + 1 && h < Math.Max(from, to) - 1),
                    $"{mode}: the height jumped from {from} to {to}");
                Assert.False(bar, $"{mode}: a scroll bar showed during the glide");
                Assert.False(body.ClipToBounds);                                // settled: nothing clipped
            }

            await Glide("Video", video);
            await Glide("Artwork", artwork);
            Assert.True(body.Bounds.Height < 120);
        }
        finally { dialog.Close(); await Pump(250); }
    }

    /// <summary>The smallest window (780 x 500): the card stays inside it and its body scrolls.</summary>
    [AvaloniaFact]
    public async Task SmallestWindow_TheCardFits_AndScrolls()
    {
        EnsureAppStyles();
        var s = await MakeAsync();
        s.Model.PickFile = () => Task.FromResult<string?>(null);
        await s.Model.SelectModeCommand.ExecuteAsync("Video");
        var dialog = new LyricsBackgroundColorDialog { DataContext = s.Model, Width = 780, Height = 500 };
        dialog.Show();
        try
        {
            var card = Named<Grid>(dialog, "PickerCard");
            var scroller = Named<ScrollViewer>(dialog, "BodyScroller");
            Assert.True(await Until(() => card.Bounds.Height > 0 && scroller.Extent.Height > 0));
            await Pump(400);
            _o.WriteLine($"card {card.Bounds}, viewport {scroller.Viewport}, extent {scroller.Extent}");
            Assert.True(card.Bounds.Height <= 500 - 40, $"the card is {card.Bounds.Height} tall in a 500 window");
            Assert.True(scroller.Extent.Height > scroller.Viewport.Height + 50, "the body does not scroll");
            var top = card.TranslatePoint(default, dialog)!.Value.Y;
            Assert.True(top >= 0 && top + card.Bounds.Height <= 500, $"the card runs off the window ({top})");
        }
        finally { dialog.Close(); await Pump(250); }
    }

    // ── Pictures ──

    /// <summary>
    /// Real Skia: the pop-up in all four modes on a dark and the Light theme, and at the smallest
    /// window. Explicit only: NOCTIS_TEST_SKIA=1 and NOCTIS_LYRICSBG_SHOTS_DIR names the folder.
    /// </summary>
    [AvaloniaFact]
    public async Task Shots_SavePngs()
    {
        var dir = Environment.GetEnvironmentVariable("NOCTIS_LYRICSBG_SHOTS_DIR");
        if (!HeadlessTestApp.RealRendering || string.IsNullOrEmpty(dir)) return;
        Directory.CreateDirectory(dir);
        EnsureAppStyles();

        var cover = Path.Combine(_dir, "cover.png");
        using (var bmp = new SKBitmap(600, 600))
        using (var canvas = new SKCanvas(bmp))
        using (var paint = new SKPaint())
        {
            paint.Shader = SKShader.CreateLinearGradient(new SKPoint(0, 0), new SKPoint(600, 600),
                new[] { SKColor.Parse("#D9480F"), SKColor.Parse("#7B2CBF"), SKColor.Parse("#1D3557") }, SKShaderTileMode.Clamp);
            canvas.DrawRect(0, 0, 600, 600, paint);
            using var img = SKImage.FromBitmap(bmp);
            using var data = img.Encode(SKEncodedImageFormat.Png, 100);
            File.WriteAllBytes(cover, data.ToArray());
        }
        DominantColorExtractor.WarmFromFile(cover);

        var shots = new (string Name, ThemeVariant Theme, int W, int H, string Mode, string Culture)[]
        {
            ("artwork-dark", ThemeVariant.Dark, 1280, 860, "Artwork", "en"),
            ("solid-dark", ThemeVariant.Dark, 1280, 860, "Solid", "en"),
            ("gradient-dark", ThemeVariant.Dark, 1280, 860, "Gradient", "en"),
            ("video-dark", ThemeVariant.Dark, 1280, 860, "Video", "en"),
            ("songvideo-dark", ThemeVariant.Dark, 1280, 860, "SongVideo", "en"),
            ("artwork-light", ThemeVariant.Light, 1280, 860, "Artwork", "en"),
            ("solid-light", ThemeVariant.Light, 1280, 860, "Solid", "en"),
            ("gradient-light", ThemeVariant.Light, 1280, 860, "Gradient", "en"),
            ("video-light", ThemeVariant.Light, 1280, 860, "Video", "en"),
            ("songvideo-light", ThemeVariant.Light, 1280, 860, "SongVideo", "en"),
            ("small-780x500-artwork", ThemeVariant.Dark, 780, 500, "Artwork", "en"),
            ("small-780x500-video", ThemeVariant.Dark, 780, 500, "Video", "en"),
            // The longest languages.
            ("de-artwork", ThemeVariant.Dark, 1280, 860, "Artwork", "de"),
            ("de-video", ThemeVariant.Dark, 1280, 860, "Video", "de"),
            ("de-songvideo", ThemeVariant.Dark, 1280, 860, "SongVideo", "de"),
            ("de-musicvideo", ThemeVariant.Dark, 1280, 860, "MusicVideo", "de"),
            ("fr-artwork", ThemeVariant.Dark, 1280, 860, "Artwork", "fr"),
            ("fr-video", ThemeVariant.Dark, 1280, 860, "Video", "fr"),
            ("fr-songvideo", ThemeVariant.Dark, 1280, 860, "SongVideo", "fr"),
            ("fr-musicvideo", ThemeVariant.Dark, 1280, 860, "MusicVideo", "fr"),
        };
        foreach (var shot in shots)
        {
            var s = await MakeAsync();
            // After Settings has loaded: it applies its own language choice.
            Loc.Instance.SetCulture(shot.Culture);
            var song = Song("Soy Peor");
            s.Player.CurrentTrack = song;
            s.Player.CurrentArtPath = cover;
            s.Player.AlbumArt = new Bitmap(cover);
            s.Model.PickFile = () => Task.FromResult<string?>(Clip("night drive"));
            s.Settings.SelectedFlowingOption = s.Settings.FlowingOptions.First(o => o.Key == FlowingStyles.Drift);
            switch (shot.Mode)
            {
                case "Solid":
                    await s.Model.SelectModeCommand.ExecuteAsync("Solid");
                    await s.Lyrics.SetBackgroundColorCommand.ExecuteAsync("#5C8A6E");
                    break;
                case "Gradient":
                    await s.Model.SelectModeCommand.ExecuteAsync("Gradient");
                    await s.Lyrics.SetBackgroundColorCommand.ExecuteAsync("grad:#134E5E,#71B280");
                    break;
                case "Video":
                    await s.Model.SelectModeCommand.ExecuteAsync("Video");
                    await s.Model.ChooseDefaultVideoCommand.ExecuteAsync(null);
                    break;
                case "MusicVideo":
                    s.Settings.MusicVideoAsBackground = true;
                    s.Player.CurrentMusicVideoPath = Clip("music video");
                    break;
                case "SongVideo":
                    await s.Settings.SetLyricsBackgroundOverrideAsync(LyricsBackgroundOverrides.KeyForTrack(song), Clip("own"));
                    s.Player.CurrentTrack = Song("Other");
                    s.Player.CurrentTrack = song;
                    await s.Player.OwnLyricsVideoProbe;
                    break;
            }
            s.Model.Refresh();
            await Pump(100);
            var owner = new Window
            {
                Width = shot.W, Height = shot.H, RequestedThemeVariant = shot.Theme,
                Content = new LyricsView { DataContext = s.Lyrics },
            };
            owner.Show();
            await Pump(300);
            var page = owner.CaptureRenderedFrame()!;
            var dialog = new LyricsBackgroundColorDialog { DataContext = s.Model, RequestedThemeVariant = shot.Theme };
            DialogHelper.SizeToOwner(dialog, owner);
            dialog.Width = shot.W;
            dialog.Height = shot.H;
            dialog.Background = new ImageBrush(page) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top };
            _ = dialog.ShowDialog(owner);
            var host = dialog.GetVisualDescendants().OfType<PillDialogHost>().Single();
            await Until(() => host.Card is { Opacity: > 0.999 });
            await Pump(500);
            var path = Path.Combine(dir, $"built-lyricsbg-{shot.Name}.png");
            dialog.CaptureRenderedFrame()!.Save(path);
            _o.WriteLine(path);
            dialog.Close();
            await Pump(250);
            owner.Close();
            s.Model.Dispose();
        }
        Loc.Instance.SetCulture("en");
    }
}

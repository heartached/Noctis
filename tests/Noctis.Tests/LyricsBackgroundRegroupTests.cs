using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Controls;
using Noctis.Helpers;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Discord 11-29 (Halil): "lyrics background settings are way too spread out right now. Some
/// options are in the top pill, others are in Settings, and others are buried inside the
/// right-click context menu." The background colour was only in the island's ⋯ menu, the
/// background video and the music video switches only in Lyrics Studio's Backdrops fold, the
/// flowing style and Behind the Sidebar in the Lyrics page card, and the island's song submenu
/// had a different set from the song menus. Now: one Lyrics background section in Settings ›
/// Lyrics with Music videos right below it, one step there from the lyrics page and from Lyrics
/// Studio, and the per-song actions the same in every menu.
/// </summary>
public class LyricsBackgroundRegroupTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "NoctisTests", "lbgregroup-" + Guid.NewGuid().ToString("N"));

    public LyricsBackgroundRegroupTests()
    {
        Directory.CreateDirectory(_root);
        Loc.Instance.SetCulture("en");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    private sealed class NoOpHistory : IPlayHistoryService
    {
        public IReadOnlyList<PlayHistoryEvent> Events => Array.Empty<PlayHistoryEvent>();
        public Task PreloadAsync() => Task.CompletedTask;
        public void RecordPlay(Track track) { }
        public void RecordSkip(Track track) { }
        public Task FlushAsync() => Task.CompletedTask;
    }

    private static void EnsureAppStyles()
    {
        var app = Application.Current!;
        if (app.Resources.TryGetResource("HeartFillIcon", null, out _)) return;
        app.Resources["InterSemiBold"] = FontFamily.Default;
        app.Resources.MergedDictionaries.Add(new ResourceInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Icons.axaml") });
        app.Styles.Add(new StyleInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Styles.axaml") });
    }

    private static IEnumerable<string> Texts(Control root) =>
        root.GetLogicalDescendants().OfType<TextBlock>().Select(t => t.Text ?? string.Empty);

    /// <summary>Every lyrics background option is in Settings › Lyrics, in the Lyrics background
    /// section or the Music videos one right below it, and no longer in the Lyrics page card.</summary>
    [AvaloniaFact]
    public async Task Settings_OneLyricsBackgroundGroup_WithMusicVideosBelowIt()
    {
        EnsureAppStyles();
        var vm = new SettingsViewModel(new PersistenceService(_root), new FakeLibraryService(), new NoOpHistory());
        await vm.LoadAsync();
        var keep = SettingsView.WarmUpEnabled;
        SettingsView.WarmUpEnabled = false;
        var win = new Window { Width = 1000, Height = 1400 };
        try
        {
            var view = new SettingsView { DataContext = vm };
            win.Content = view;
            win.Show();
            vm.SelectedSettingsTab = SettingsViewModel.TabLyrics;
            Dispatcher.UIThread.RunJobs();

            var card = view.FindControl<Border>("LyricsBackgroundCard")!;
            var inCard = Texts(card).ToList();
            foreach (var key in new[] { "PlaybackBar.BackgroundColor", "Settings.FlowingLyricsBackground",
                         "Settings.LyricsBackgroundVideo", "Settings.PauseVideoWithPlayback", "Settings.LyricsBackgroundBehindSidebar" })
                Assert.Contains(Loc.T(key), inCard);

            var local = Texts(view.FindControl<Border>("LocalMusicVideosCard")!).ToList();
            foreach (var key in new[] { "LyricsStudio.ShowMusicVideos", "LyricsStudio.MusicVideoBehindLyrics",
                         "LyricsStudio.RoundedCorners", "LyricsStudio.MusicVideoAudio" })
                Assert.Contains(Loc.T(key), local);

            // Order on the page: Lyrics background, then Music videos (the YouTube card, then the local one).
            var page = view.FindControl<StackPanel>("LyricsTabPanel")!;
            var children = page.Children.ToList();
            var title = children.IndexOf(view.FindControl<TextBlock>("LyricsBackgroundSectionTitle")!);
            var musicTitle = children.FindIndex(c => c is TextBlock t && t.Text == Loc.T("Settings.Section.MusicVideos"));
            Assert.Equal(title + 1, children.IndexOf(card));
            Assert.Equal(title + 2, musicTitle);
            Assert.Equal(musicTitle + 2, children.IndexOf(view.FindControl<Border>("LocalMusicVideosCard")!));

            // Moved, not copied: the Lyrics page card no longer holds them.
            var lyricsPageCard = (Border)children[children.FindIndex(c => c is TextBlock t && t.Text == Loc.T("Settings.Section.LyricsPage")) + 1];
            if (lyricsPageCard.Classes.Contains("group-card") == false) // presets card first when a pack has some
                lyricsPageCard = (Border)children.Skip(children.IndexOf(lyricsPageCard) + 1).First(c => c is Border b && b.Classes.Contains("group-card"));
            Assert.DoesNotContain(Loc.T("Settings.FlowingLyricsBackground"), Texts(lyricsPageCard));
            Assert.DoesNotContain(Loc.T("Settings.LyricsBackgroundBehindSidebar"), Texts(lyricsPageCard));

            // The page's entry lands on the Lyrics tab, on this section.
            vm.SelectedSettingsTab = SettingsViewModel.TabAppearance;
            var before = vm.LyricsBackgroundScrollRequest;
            vm.RequestLyricsBackgroundSection();
            Assert.Equal(SettingsViewModel.TabLyrics, vm.SelectedSettingsTab);
            Assert.Equal(before + 1, vm.LyricsBackgroundScrollRequest);
        }
        finally
        {
            win.Close();
            SettingsView.WarmUpEnabled = keep;
        }
    }

    [AvaloniaFact]
    public void LyricsStudio_NoLongerFoldsOutItsOwnCopyOfTheSwitches()
    {
        EnsureAppStyles();
        var page = new LyricsStudioPageViewModel(new FakeLibraryService(), () => true, _ => null!);
        var view = new LyricsStudioView { DataContext = page };
        var win = new Window { Width = 1300, Height = 900, Content = view };
        win.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            Assert.Empty(view.GetLogicalDescendants().OfType<LottieToggle>());
            Assert.Contains(view.GetLogicalDescendants().OfType<Button>(),
                b => Equals(b.Content, Loc.T("PlaybackBar.LyricsBackgroundSettings")));
        }
        finally { win.Close(); }
    }

    // On the UI thread like the rest of the class: the constructor switches the language, and
    // off that thread a Settings view left by an earlier test threw "a different thread owns it".
    [AvaloniaFact]
    public void LyricsPage_IslandEntry_AsksForTheSettingsSection()
    {
        var player = new PlayerViewModel(new FakeAudioPlayer(), new FakeLibraryService(),
            new TestPersistenceService(), new FakeAnimatedCoverService());
        var asked = 0;
        player.LyricsBackgroundSettingsRequested += (_, _) => asked++;
        player.OpenLyricsBackgroundSettingsCommand.Execute(null);
        Assert.Equal(1, asked);
    }

    /// <summary>The song's own video: the same items, order and commands in the song menus and
    /// in the island's ⋯ ▸ Lyrics Background Video.</summary>
    [AvaloniaFact]
    public void SongVideoActions_SameSetAndOrder_InTheSongMenuAndTheIsland()
    {
        EnsureAppStyles();
        var builder = new TrackContextMenuBuilder();
        builder.Build("Remove", null, new Border(), v2: true);
        var song = builder.LyricsBackground.Items.OfType<MenuItem>().ToList();

        var player = new PlayerViewModel(new FakeAudioPlayer(), new FakeLibraryService(),
            new TestPersistenceService(), new FakeAnimatedCoverService());
        var bar = new PlaybackBarView { DataContext = player, CompactWhenLyricsPageActive = false };
        var win = new Window { Width = 1280, Height = 900, Content = bar };
        win.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var island = ((MenuItem)bar.FindControl<MenuItem>("LyricsBackgroundClearMenuItem")!.Parent!).Items.OfType<MenuItem>().ToList();

            Assert.Equal(Loc.T("AlbumDetail.LyricsBackgroundVideo"), builder.LyricsBackground.Header);
            Assert.Equal(new[] { "Menu.ChooseSongVideo", "Menu.MusicVideoFromYouTube", "LyricsVideo.InStep", "AlbumDetail.UseDefaultVideo" }.Select(Loc.T),
                song.Select(i => i.Header as string));
            Assert.Equal(song.Select(i => i.Header as string), island.Select(i => i.Header as string));
            Assert.Same(LyricsBackgroundOverrides.ChooseForTrackCommand, island[0].Command);
            Assert.Same(LyricsBackgroundOverrides.ToggleInStepForTrackCommand, island[2].Command);
            Assert.Same(LyricsBackgroundOverrides.ClearForTrackCommand, island[3].Command);
            Assert.Same(LyricsBackgroundOverrides.ToggleInStepForTrackCommand, song[2].Command);
            // The island's lyrics group no longer repeats Music Video from YouTube at the top level.
            Assert.Null(bar.FindControl<MenuItem>("MusicVideoFromYouTubeMenuItem"));
            Assert.NotNull(bar.FindControl<MenuItem>("LyricsBackgroundSettingsMenuItem"));
        }
        finally { win.Close(); }
    }
}

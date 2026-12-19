using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;
using Noctis.Services.YouTube;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>Settings sweep 12-19, Player and Lyrics tabs: rows that did not follow a language
/// switch, a search, or an edit the way the rest of Settings does.</summary>
[Collection("Localization")]
public sealed class PlayerLyricsSettings1219Tests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "NoctisTests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    /// <summary>Settings › Lyrics › Music videos: "2160p (Max)" in the Video Quality picker and the
    /// "No saved videos yet." line are built with Loc.T, and stayed English after a switch to
    /// Russian until the next restart (the line until a video was saved or removed).</summary>
    [AvaloniaFact]
    public async Task MusicVideoQualityPicker_AndSavedVideosLine_FollowALanguageSwitch()
    {
        try
        {
            var vm = new SettingsViewModel(new PersistenceService(Path.Combine(_root, "profile")), new FakeLibraryService(), new NoOpPlayHistory());
            await vm.LoadAsync();
            var store = new MusicVideoChoiceStore(Path.Combine(_root, "choices.json"));
            var saver = new MusicVideoSaver(new MusicVideoStreamService(new NoVideos(), store), store,
                (_, _, _, _) => Task.FromResult(string.Empty), (_, _) => Task.FromResult<string?>(null), (_, _) => { });
            vm.AttachMusicVideoSaver(saver);
            await Until(() => vm.SavedMusicVideosText.Length > 0);
            Assert.Equal("No saved videos yet.", vm.SavedMusicVideosText);
            vm.MusicVideoQuality = MusicVideoQualities.P2160;
            Assert.Equal("2160p (Max)", vm.SelectedMusicVideoQualityOption!.Label);

            vm.LanguageChoice = vm.LanguageOptions.Single(o => o.Code == "ru");

            Assert.Equal("2160p (макс.)", vm.MusicVideoQualityOptions.Last().Label);
            Assert.Equal(MusicVideoQualities.P2160, vm.SelectedMusicVideoQualityOption!.Value); // the choice is kept
            Assert.Equal("2160p (макс.)", vm.SelectedMusicVideoQualityOption.Label);
            Assert.Equal("Сохранённых видео пока нет.", vm.SavedMusicVideosText);
        }
        finally { Loc.Instance.SetCulture("en"); }
    }

    /// <summary>Settings › Lyrics › Saving lyrics: "Subfolder name" and "Lyrics folder" sit in folds
    /// the Lyrics Location picker opens. While lyrics stay beside the songs (the default) a search
    /// for either found no card, unlike every other fold a choice in its own card opens.</summary>
    [AvaloniaFact]
    public async Task SettingsSearch_FindsTheLyricsLocationCard_ForItsFoldedRows()
    {
        var vm = new SettingsViewModel(new PersistenceService(Path.Combine(_root, "profile")), new FakeLibraryService(), new NoOpPlayHistory());
        await vm.LoadAsync();
        Assert.False(vm.IsLyricsLocationSubfolder);
        Assert.False(vm.IsLyricsLocationCentral);
        var view = new SettingsView { DataContext = vm };
        var window = new Window { Width = 920, Height = 720, Content = view };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var picker = Loc.T("Settings.LyricsLocation");
            var box = view.FindControl<TextBox>("SettingsSearchBox")!;
            foreach (var word in new[] { Loc.T("Settings.LyricsSubfolderName"), Loc.T("Settings.LyricsFolder") })
            {
                box.Text = word;
                Dispatcher.UIThread.RunJobs();
                var hit = view.SearchIndexForTests!.Query(word)
                    .FirstOrDefault(e => e.Card.GetLogicalDescendants().OfType<TextBlock>().Any(t => t.Text == picker));
                Assert.True(hit != null, $"'{word}' did not find the card with '{picker}'");
            }
        }
        finally { window.Close(); }
    }

    /// <summary>The Subfolder Name box refuses a name that is not one plain folder name ("a/b"):
    /// the box itself must show the name in use again, not the refused one.</summary>
    [AvaloniaFact]
    public async Task SubfolderNameBox_ShowsTheNameInUse_AfterARefusedName()
    {
        var vm = new SettingsViewModel(new PersistenceService(Path.Combine(_root, "profile")), new FakeLibraryService(), new NoOpPlayHistory());
        await vm.LoadAsync();
        // Layout B (owner 12-19): the box is on the Lyrics tab's Saving sub-tab.
        vm.ShowSettingsTab(SettingsViewModel.TabLyrics, SettingsViewModel.SubLyricsSaving);
        vm.SelectedLyricsLocationOption = vm.LyricsLocationOptions.Single(o => o.Value == "Subfolder");
        var view = new SettingsView { DataContext = vm };
        var window = new Window { Width = 920, Height = 720, Content = view };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var name = Loc.T("Settings.LyricsSubfolderName");
            var box = view.GetVisualDescendants().OfType<TextBox>()
                .Single(t => Avalonia.Automation.AutomationProperties.GetName(t) == name);
            var inUse = vm.LyricsSubfolderName;
            box.Focus();
            box.Text = "a/b";
            view.FindControl<TextBox>("SettingsSearchBox")!.Focus(); // leaving the box commits it
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(inUse, vm.LyricsSubfolderName);
            Assert.Equal(inUse, box.Text);
        }
        finally { window.Close(); }
    }

    private static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 200 && !done(); i++)
        {
            await Task.Delay(10);
            Dispatcher.UIThread.RunJobs();
        }
    }

    private sealed class NoVideos : IYouTubeVideoSource
    {
        public bool IsAvailable => false;
        public Task<IReadOnlyList<YouTubeVideoInfo>> SearchAsync(string query, int count, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<YouTubeVideoInfo>>(Array.Empty<YouTubeVideoInfo>());
        public Task<YouTubeVideoInfo?> GetInfoAsync(string url, CancellationToken ct) => Task.FromResult<YouTubeVideoInfo?>(null);
        public Task<string> ResolveStreamUrlAsync(string videoId, int maxHeight, CancellationToken ct)
            => throw new InvalidOperationException("no network in tests");
    }

    private sealed class NoOpPlayHistory : IPlayHistoryService
    {
        public IReadOnlyList<PlayHistoryEvent> Events => Array.Empty<PlayHistoryEvent>();
        public Task PreloadAsync() => Task.CompletedTask;
        public void RecordPlay(Track track) { }
        public void RecordSkip(Track track) { }
        public Task FlushAsync() => Task.CompletedTask;
    }
}

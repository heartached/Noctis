using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>12-18 Folders page sweep: what the page shows and keeps while the library changes.</summary>
public class FoldersPage1218Tests
{
    private sealed class SettingsPersistence : TestPersistenceService
    {
        public AppSettings Settings { get; set; } = new();
        /// <summary>When set, the next load waits on it (a slow settings read).</summary>
        public Task<AppSettings>? NextLoad { get; set; }
        public override Task<AppSettings> LoadSettingsAsync()
        {
            var next = NextLoad;
            NextLoad = null;
            return next ?? Task.FromResult(Settings);
        }
    }

    private static readonly string Root = TestPaths.Primary("Music");

    private static Track Song(string title, params string[] parts) => new()
    {
        Id = Guid.NewGuid(), Title = title, Artist = "A", Album = "B",
        Duration = TimeSpan.FromMinutes(3),
        FilePath = Path.Combine(Root, Path.Combine(parts)),
    };

    private static (FakeLibraryService lib, SettingsPersistence persistence, LibraryFoldersViewModel vm) Make()
    {
        var lib = new FakeLibraryService();
        var persistence = new SettingsPersistence();
        persistence.Settings.MusicFolders.Add(Root);
        var player = new PlayerViewModel(new FakeAudioPlayer(), lib, persistence, new FakeAnimatedCoverService());
        var vm = new LibraryFoldersViewModel(lib, player, persistence, new SidebarViewModel(persistence, lib));
        return (lib, persistence, vm);
    }

    private static Task RefreshAsync(LibraryFoldersViewModel vm)
    {
        vm.MarkDirty();
        var method = typeof(LibraryFoldersViewModel).GetMethod("RefreshAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        return (Task)method.Invoke(vm, null)!;
    }

    private static void EnsureAppStyles()
    {
        var app = Application.Current!;
        if (app.Resources.TryGetResource("HeartFillIcon", null, out _)) return;
        app.Resources["InterSemiBold"] = FontFamily.Default;
        app.Resources.MergedDictionaries.Add(new ResourceInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Icons.axaml") });
        app.Styles.Add(new StyleInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Styles.axaml") });
    }

    private static void Pump(int n = 3)
    {
        for (var i = 0; i < n; i++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task PumpUntil(Func<bool> condition, int budgetMs = 5000)
    {
        var deadline = Environment.TickCount64 + budgetMs;
        while (Environment.TickCount64 < deadline && !condition())
        {
            Pump(1);
            await Task.Delay(5);
        }
        Pump();
    }

    /// <summary>A song added elsewhere while a deep folder is open and scrolled: the page stays in
    /// that folder at the same place, and its list is never emptied on the way.</summary>
    [AvaloniaFact]
    public async Task LibraryUpdate_WhileADeepFolderIsOpenAndScrolled_KeepsTheFolderAndTheScroll()
    {
        EnsureAppStyles();
        var (lib, _, vm) = Make();
        for (var i = 0; i < 300; i++)
            lib.TrackList.Add(Song($"Song {i:000}", "Deep", "Sub", $"{i:000}.flac"));
        lib.TrackList.Add(Song("Other", "Other", "o.flac"));

        var view = new LibraryFoldersView { DataContext = vm };
        var window = new Window { Width = 1400, Height = 900, Content = view };
        window.Show();
        vm.IsActive = true;
        await PumpUntil(() => vm.RootNodes.Count > 0);
        var root = vm.RootNodes[0];
        root.IsExpanded = true;
        var deep = root.Children.Single(n => n.DisplayName == "Deep");
        deep.IsExpanded = true;
        var sub = deep.Children.Single();
        vm.SelectedNode = sub;
        await PumpUntil(() => vm.SelectedFolderTracks.Count == 300);

        var list = view.FindControl<ListBox>("TrackList")!;
        var sv = list.FindDescendantOfType<ScrollViewer>()!;
        sv.Offset = new Vector(0, 4000);
        Pump();
        var before = sv.Offset.Y;
        Assert.True(before > 1000, $"scrolled to {before}");

        var emptied = false;
        vm.SelectedFolderTracks.CollectionChanged += (_, _) => { if (vm.SelectedFolderTracks.Count == 0) emptied = true; };
        lib.TrackList.Add(Song("New", "Other", "n.flac"));
        lib.RaiseLibraryUpdated();
        await PumpUntil(() => !ReferenceEquals(vm.RootNodes[0], root));

        Assert.Equal(sub.FullPath, vm.SelectedNode?.FullPath);
        Assert.Equal(300, vm.SelectedFolderTracks.Count);
        Assert.False(emptied, "the open folder's list was emptied during the refresh");
        Assert.Equal(before, sv.Offset.Y, 1);
        window.Close();
    }

    /// <summary>Leaving the page (its view is thrown away) and coming back on a new view keeps
    /// the open deep folder and its list.</summary>
    [AvaloniaFact]
    public async Task ComingBack_OnANewView_KeepsTheOpenDeepFolder()
    {
        EnsureAppStyles();
        var (lib, _, vm) = Make();
        for (var i = 0; i < 40; i++)
            lib.TrackList.Add(Song($"Song {i:000}", "Deep", "Sub", $"{i:000}.flac"));
        var window = new Window { Width = 1400, Height = 900, Content = new LibraryFoldersView { DataContext = vm } };
        window.Show();
        vm.IsActive = true;
        await PumpUntil(() => vm.RootNodes.Count > 0);
        var sub = vm.RootNodes[0].Children.Single().Children.Single();
        vm.SelectedNode = sub;
        Pump();

        window.Content = null;
        vm.IsActive = false;
        Pump();
        window.Content = new LibraryFoldersView { DataContext = vm };
        vm.IsActive = true;
        Pump();

        Assert.Same(sub, vm.SelectedNode);
        Assert.Equal(40, vm.SelectedFolderTracks.Count);
        window.Close();
    }

    /// <summary>"Playing from" the open folder after leaving the page scrolled down: coming back on
    /// a new view goes to the song, not to where the list was scrolled when the page was left.</summary>
    [AvaloniaFact]
    public async Task PlayingFromLink_OnANewView_ShowsTheSong_NotTheOldScroll()
    {
        EnsureAppStyles();
        var (lib, _, vm) = Make();
        for (var i = 0; i < 300; i++)
            lib.TrackList.Add(Song($"Song {i:000}", "A", $"{i:000}.flac"));
        var target = Song("Target", "A", "!first.flac");
        target.TrackNumber = -1; // first in the folder
        lib.TrackList.Add(target);
        var window = new Window { Width = 1400, Height = 900, Content = new LibraryFoldersView { DataContext = vm } };
        window.Show();
        vm.IsActive = true;
        await PumpUntil(() => vm.RootNodes.Count > 0);
        vm.SelectedNode = vm.RootNodes[0].Children.Single(n => n.DisplayName == "A");
        await PumpUntil(() => vm.SelectedFolderTracks.Count == 301);
        var oldView = (LibraryFoldersView)window.Content!;
        oldView.FindControl<ListBox>("TrackList")!.FindDescendantOfType<ScrollViewer>()!.Offset = new Vector(0, 4000);
        Pump();

        // Leave the page, then come back through the "Playing from B" link (MainWindowViewModel:
        // Navigate, then RevealTrack posted at Background priority).
        window.Content = null;
        vm.IsActive = false;
        Pump();
        Assert.True(vm.SavedScrollOffset > 1000);
        var view = new LibraryFoldersView { DataContext = vm };
        window.Content = view;
        vm.IsActive = true;
        Dispatcher.UIThread.Post(() => vm.RevealTrack(target, Path.Combine(Root, "A")), DispatcherPriority.Background);
        Pump(10);

        var list = view.FindControl<ListBox>("TrackList")!;
        Assert.Same(target, list.SelectedItem);
        Assert.Equal(0, list.FindDescendantOfType<ScrollViewer>()!.Offset.Y, 1);
        window.Close();
    }

    /// <summary>Two refreshes overlap (a slow settings read, then a quick one after the media
    /// folders changed): the older one finishing last must not put the old tree back.</summary>
    [AvaloniaFact]
    public async Task OverlappingRefreshes_TheOlderFinishingLast_DoesNotBringBackTheOldTree()
    {
        var (lib, persistence, vm) = Make();
        var other = TestPaths.Primary("Other Music");
        lib.TrackList.Add(Song("In Music", "A", "a.flac"));
        lib.TrackList.Add(new Track { Id = Guid.NewGuid(), Title = "In Other", FilePath = Path.Combine(other, "b.flac") });

        var oldSettings = new AppSettings();
        oldSettings.MusicFolders.Add(Root);
        var slow = new TaskCompletionSource<AppSettings>();
        persistence.NextLoad = slow.Task;
        var first = RefreshAsync(vm);

        // Meanwhile the media folders change to "Other Music" and a second refresh runs to the end.
        persistence.Settings = new AppSettings();
        persistence.Settings.MusicFolders.Add(other);
        await RefreshAsync(vm);
        Assert.Equal(other, vm.RootNodes.Single().FullPath);

        slow.SetResult(oldSettings);
        await first;

        Assert.Equal(other, vm.RootNodes.Single().FullPath);
    }

    /// <summary>A search in the open folder scrolls to its first match once; a library update
    /// afterwards does not scroll the user back there.</summary>
    [AvaloniaFact]
    public async Task Search_InTheOpenFolder_IsNotRevealedAgain_ByALibraryUpdate()
    {
        var (lib, _, vm) = Make();
        for (var i = 0; i < 50; i++)
            lib.TrackList.Add(Song($"Song {i:000}", "A", $"{i:000}.flac"));
        await RefreshAsync(vm);
        vm.SelectedNode = vm.RootNodes.Single().Children.Single();
        var reveals = 0;
        vm.ScrollToTrackRequested += (_, _) => reveals++;

        vm.ApplyFilter("Song 040");
        Assert.Equal(1, reveals);

        lib.TrackList.Add(Song("Elsewhere", "B", "b.flac"));
        await RefreshAsync(vm);

        Assert.Equal(50, vm.SelectedFolderTracks.Count);
        Assert.Equal(1, reveals);
    }

    /// <summary>A folder's count in the tree is what opening it lists: songs in a hidden
    /// sub-folder are left out of both.</summary>
    [AvaloniaFact]
    public async Task TreeCount_OfAFolderWithAHiddenSubFolder_IsWhatOpeningItLists()
    {
        var (lib, _, vm) = Make();
        lib.TrackList.Add(Song("r1", "Rock", "r1.flac"));
        lib.TrackList.Add(Song("r2", "Rock", "Live", "r2.flac"));
        lib.TrackList.Add(Song("j1", "Jazz", "j1.flac"));
        lib.HiddenList.Add(Path.Combine(Root, "Rock", "Live"));
        await RefreshAsync(vm);

        var root = vm.RootNodes.Single();
        var rock = root.Children.Single(n => n.DisplayName == "Rock");
        vm.SelectedNode = root;
        Assert.Equal(vm.SelectedFolderTracks.Count, root.TotalTrackCount);
        vm.SelectedNode = rock;
        Assert.Equal(vm.SelectedFolderTracks.Count, rock.TotalTrackCount);
    }
}

[Collection("Localization")]
public class FoldersPageHeaderLanguage1218Tests
{
    /// <summary>With no folder open the header was the binding's English fallback "Select a
    /// folder" in every language.</summary>
    [AvaloniaFact]
    public void NoFolderOpen_HeaderIsInTheUiLanguage()
    {
        try
        {
            Noctis.Localization.Loc.Instance.SetCulture("de");
            var lib = new FakeLibraryService();
            var persistence = new TestPersistenceService();
            var player = new PlayerViewModel(new FakeAudioPlayer(), lib, persistence, new FakeAnimatedCoverService());
            var vm = new LibraryFoldersViewModel(lib, player, persistence, new SidebarViewModel(persistence, lib));
            var view = new LibraryFoldersView { DataContext = vm };
            var window = new Window { Width = 1200, Height = 800, Content = view };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            var shown = view.GetVisualDescendants().OfType<TextBlock>()
                .Where(t => t.IsEffectivelyVisible && t.FontSize == 14 && t.FontWeight == FontWeight.SemiBold)
                .Select(t => t.Text).ToList();
            Assert.DoesNotContain("Select a folder", shown);
            Assert.Contains("Kein Ordner ausgewählt", shown);
            window.Close();
        }
        finally
        {
            Noctis.Localization.Loc.Instance.SetCulture("en");
        }
    }

    /// <summary>A live language switch with a folder open: the "2 items · 1 MB" line beside its
    /// name follows it (it was built once, when the folder was opened).</summary>
    [AvaloniaFact]
    public void LanguageSwitch_WithAFolderOpen_UpdatesItsItemsLine()
    {
        try
        {
            var lib = new FakeLibraryService();
            var root = TestPaths.Primary("Music");
            lib.TrackList.Add(new Track { Id = Guid.NewGuid(), Title = "a", FilePath = Path.Combine(root, "A", "a.flac"), FileSize = 1 << 20 });
            lib.TrackList.Add(new Track { Id = Guid.NewGuid(), Title = "b", FilePath = Path.Combine(root, "A", "b.flac"), FileSize = 1 << 20 });
            var persistence = new TestPersistenceService();
            var player = new PlayerViewModel(new FakeAudioPlayer(), lib, persistence, new FakeAnimatedCoverService());
            using var vm = new LibraryFoldersViewModel(lib, player, persistence, new SidebarViewModel(persistence, lib));
            // Songs added on their own make their folder a root (GitHub #108): no settings needed.
            foreach (var t in lib.TrackList) t.AddedIndividually = true;
            vm.IsActive = true;
            Dispatcher.UIThread.RunJobs();
            var deadline = Environment.TickCount64 + 5000;
            while (vm.RootNodes.Count == 0 && Environment.TickCount64 < deadline) Dispatcher.UIThread.RunJobs();
            vm.SelectedNode = vm.RootNodes.Single();
            Assert.StartsWith("2 items", vm.FolderSummaryText);

            Noctis.Localization.Loc.Instance.SetCulture("de");

            Assert.StartsWith("2 Elemente", vm.FolderSummaryText);
        }
        finally
        {
            Noctis.Localization.Loc.Instance.SetCulture("en");
        }
    }
}

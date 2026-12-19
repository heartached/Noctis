using System.Diagnostics;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-19 Settings sweep, Library and Advanced tabs: rows that kept English (or the old language)
/// after a language switch, and a destructive button that acted on the first click.
/// </summary>
[Collection("Localization")]
public class SettingsLibraryAdvanced1219Tests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "NoctisTests", Guid.NewGuid().ToString("N"));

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

    private static async Task PumpAsync(int ms)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(5);
        }
        Dispatcher.UIThread.RunJobs();
    }

    private static Track Song(string title) => new()
    {
        Id = Guid.NewGuid(), Title = title, Artist = "Juice WRLD", FilePath = $"/music/{title}.flac",
    };

    /// <summary>Settings › Library › Scan Library ended on "N tracks found." built in code: English
    /// in every language, and "1 tracks found." for one song.</summary>
    [AvaloniaFact]
    public async Task ScanResult_CountsTheSongs_InTheChosenLanguage_WithItsPluralForm()
    {
        try
        {
            using var persistence = new TestPersistenceService();
            var lib = new FakeLibraryService();
            lib.TrackList.Add(Song("One"));
            var vm = new SettingsViewModel(persistence, lib, new FakePlayHistory());

            await vm.RescanCommand.ExecuteAsync(null);
            Assert.Equal("1 song found.", vm.ScanStatusText);

            lib.TrackList.Add(Song("Two"));
            lib.TrackList.Add(Song("Three"));
            Loc.Instance.SetCulture("ru");
            await vm.RescanCommand.ExecuteAsync(null);
            Assert.Equal("Найдено 3 песни.", vm.ScanStatusText);
        }
        finally { Loc.Instance.SetCulture("en"); }
    }

    /// <summary>Settings › Library › Snoozed Tracks: each row said "Until Dec 20, 2026" through a
    /// StringFormat, English in every language, and of the snooze's UTC end, not the local day.</summary>
    [AvaloniaFact]
    public async Task SnoozedRow_SaysUntilInTheChosenLanguage_OnTheLocalDay()
    {
        EnsureAppStyles();
        Window? window = null;
        try
        {
            var until = DateTime.SpecifyKind(new DateTime(2030, 1, 1, 23, 30, 0), DateTimeKind.Utc);
            var local = until.ToLocalTime();
            var library = new FakeLibraryService();
            var song = Song("Lucid Dreams");
            song.SnoozedUntil = until;
            library.TrackList.Add(song);
            var vm = new SettingsViewModel(new PersistenceService(_root), library, new FakePlayHistory());
            await vm.LoadAsync();
            vm.ShowSettingsTab(SettingsViewModel.TabLibrary, SettingsViewModel.SubLibraryHidden); // layout B: its sub-tab
            vm.RefreshSnoozedTracks();
            var view = new SettingsView { DataContext = vm };
            window = new Window { Width = 1200, Height = 900, Content = view };
            window.Show();
            Pump(300);

            var scroller = view.GetVisualDescendants().OfType<ScrollViewer>().Single(s => s.Name == "SnoozedTracksScroller");
            scroller.BringIntoView();
            Pump(200);
            string UntilText() => scroller.GetVisualDescendants().OfType<TextBlock>()
                .Select(t => t.Text ?? "").Single(t => t.Contains("2030"));

            Assert.Equal("Until " + local.ToString("MMM d, yyyy", System.Globalization.CultureInfo.GetCultureInfo("en")), UntilText());

            vm.LanguageChoice = vm.LanguageOptions.Single(o => o.Code == "de");
            Pump(200);
            Assert.StartsWith("Bis ", UntilText());
            Assert.Contains(local.Day.ToString(), UntilText());
        }
        finally
        {
            Loc.Instance.SetCulture("en");
            window?.Close();
        }
    }

    /// <summary>Settings › Library › Hide Small Artists: the "3 songs" picker kept the language it
    /// was first shown in (its options were built once and compared by count only, so the shown
    /// choice never re-read its label). The NEW badge picker, rebuilt on a switch, went blank.</summary>
    [AvaloniaFact]
    public async Task SmallArtistsPicker_RelabelsOnALanguageSwitch()
    {
        EnsureAppStyles();
        Window? window = null;
        try
        {
            var vm = new SettingsViewModel(new PersistenceService(_root), new FakeLibraryService(), new FakePlayHistory());
            await vm.LoadAsync();
            vm.HideSmallArtists = true;
            vm.ShowSettingsTab(SettingsViewModel.TabLibrary, SettingsViewModel.SubLibraryGrouping); // layout B: its sub-tab
            var view = new SettingsView { DataContext = vm };
            window = new Window { Width = 1200, Height = 900, Content = view };
            window.Show();
            Pump(300);

            var combo = view.GetVisualDescendants().OfType<ComboBox>()
                .Single(c => AutomationProperties.GetName(c) == "Hide artists with fewer than");
            combo.BringIntoView();
            Pump(200);
            string Shown() => string.Join("|", combo.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).Where(t => !string.IsNullOrEmpty(t)));
            Assert.Contains("3 songs", Shown());

            // The NEW badge's length picker (Playlist Page) is rebuilt the same way on a switch.
            // Layout B: it moved to Pages › Songs and playlists.
            vm.ShowSettingsTab(SettingsViewModel.TabPages, SettingsViewModel.SubPagesPlaylists);
            Pump(300);
            var badge = view.GetVisualDescendants().OfType<ComboBox>().Single(c => c.Name == "PlaylistNewBadgeDaysCombo");
            string State(ComboBox c) => $"idx {c.SelectedIndex} item '{c.SelectedItem}' box '{c.SelectionBoxItem}'";
            Assert.Equal("7 days", badge.SelectionBoxItem?.ToString());
            vm.SelectedSettingsTab = SettingsViewModel.TabLibrary;
            Pump(300);

            vm.LanguageChoice = vm.LanguageOptions.Single(o => o.Code == "ru");
            Pump(300);
            Assert.True(badge.SelectionBoxItem?.ToString() == "7 дней", $"badge {State(badge)}");
            Assert.Equal(7, vm.PlaylistNewBadgeDays);
            vm.ShowSettingsTab(SettingsViewModel.TabLibrary, SettingsViewModel.SubLibraryGrouping);
            Pump(300);
            Assert.True(Shown().Contains("3 песни"), $"shown '{Shown()}' {State(combo)}");
            Assert.DoesNotContain("songs", Shown());
            Assert.Equal(3, vm.SmallArtistMinSongs);
        }
        finally
        {
            Loc.Instance.SetCulture("en");
            window?.Close();
        }
    }

    /// <summary>Settings › Advanced › Clear Artwork Cache deleted the covers and artist photos at
    /// the first click, though its own note says the picked photos are then lost. It asks first now,
    /// as Reset Settings does.</summary>
    [AvaloniaFact]
    public async Task ClearArtworkCache_AsksFirst_AndOnlyTheConfirmDeletes()
    {
        EnsureAppStyles();
        Window? window = null;
        try
        {
            var picked = Path.Combine(_root, "artwork", "artists", "picked.jpg");
            Directory.CreateDirectory(Path.GetDirectoryName(picked)!);
            File.WriteAllBytes(picked, new byte[] { 1, 2, 3 });

            var vm = new SettingsViewModel(new PersistenceService(_root), new FakeLibraryService(), new FakePlayHistory());
            await vm.LoadAsync();
            vm.SelectedSettingsTab = SettingsViewModel.TabAdvanced;
            var view = new SettingsView { DataContext = vm };
            window = new Window { Width = 1200, Height = 900, Content = view };
            window.Show();
            Pump(300);

            var clear = view.GetVisualDescendants().OfType<Button>()
                .Single(b => AutomationProperties.GetName(b) == "Clear Cache" && !b.Classes.Contains("danger"));
            clear.Command!.Execute(clear.CommandParameter);
            await PumpAsync(500);
            Assert.True(File.Exists(picked), "the first click deleted the picked artist photo");

            var confirm = view.GetVisualDescendants().OfType<Button>()
                .Single(b => b.Classes.Contains("danger") && AutomationProperties.GetName(b) == "Clear Cache");
            confirm.Command!.Execute(confirm.CommandParameter);
            await PumpAsync(1500);
            Assert.False(File.Exists(picked));
        }
        finally { window?.Close(); }
    }

    /// <summary>Seen live on 12-19 (German): after a language switch sixteen drop-downs showed
    /// nothing (New Playlist and Folder Position, Interface Size, Title Bar, Artist Picture, Mini
    /// Player Window, the five Queue Rows pickers, Save lyrics to, Lyrics location, Preferred
    /// lyrics type, Count a play after, Missing Songs, Output Device). Every drop-down of every
    /// Settings page that showed a choice still shows one after a switch.</summary>
    [AvaloniaFact]
    public async Task EveryDropDown_KeepsItsChoice_AfterALanguageSwitch()
    {
        EnsureAppStyles();
        Window? window = null;
        try
        {
            var vm = new SettingsViewModel(new PersistenceService(_root), new FakeLibraryService(), new FakePlayHistory());
            await vm.LoadAsync();
            var view = new SettingsView { DataContext = vm };
            window = new Window { Width = 1200, Height = 900, Content = view };
            window.Show();
            Pump(300);
            // Each page joins the tree when it is first shown.
            foreach (var section in vm.Sections)
            {
                vm.SelectedSettingsTab = section.Key;
                Pump(250);
            }

            static string NameOf(ComboBox c) => AutomationProperties.GetName(c) is { Length: > 0 } n ? n : c.Name ?? "(unnamed)";
            var picked = view.GetVisualDescendants().OfType<ComboBox>()
                .Where(c => c.SelectedItem != null && NameOf(c) != "Language")
                .ToList();
            Assert.True(picked.Count >= 20, $"only {picked.Count} drop-downs with a choice were found");

            foreach (var code in new[] { "de", "ru" })
            {
                vm.LanguageChoice = vm.LanguageOptions.Single(o => o.Code == code);
                Pump(400);
                var blank = picked.Where(c => c.SelectedItem == null || c.SelectionBoxItem == null).Select(NameOf).ToList();
                Assert.True(blank.Count == 0, $"blank after switching to {code} ({blank.Count}): {string.Join(", ", blank)}");
            }
        }
        finally
        {
            Loc.Instance.SetCulture("en");
            window?.Close();
        }
    }

    /// <summary>Seen live on 12-19: Settings closed with "Are you sure?" open under Clear Artwork
    /// Cache, and the next open showed the confirm already armed. Both confirms on the Advanced
    /// tab close with Settings and with their tab.</summary>
    [AvaloniaFact]
    public async Task DestructiveConfirms_CloseWithSettings_AndWithTheirTab()
    {
        var vm = new SettingsViewModel(new PersistenceService(_root), new FakeLibraryService(), new FakePlayHistory());
        await vm.LoadAsync();
        vm.SelectedSettingsTab = SettingsViewModel.TabAdvanced;

        vm.ShowClearArtworkCacheConfirmCommand.Execute(null);
        vm.IsResetConfirmVisible = true;
        vm.OnSettingsLeft();
        Assert.False(vm.IsClearArtworkCacheConfirmVisible, "Clear Artwork Cache confirm stayed open after Settings closed");
        Assert.False(vm.IsResetConfirmVisible, "Reset Settings confirm stayed open after Settings closed");

        vm.ShowClearArtworkCacheConfirmCommand.Execute(null);
        vm.IsResetConfirmVisible = true;
        vm.SelectedSettingsTab = SettingsViewModel.TabGeneral;
        Assert.False(vm.IsClearArtworkCacheConfirmVisible, "Clear Artwork Cache confirm stayed open on another tab");
        Assert.False(vm.IsResetConfirmVisible, "Reset Settings confirm stayed open on another tab");
    }

    private sealed class FakePlayHistory : IPlayHistoryService
    {
        public IReadOnlyList<PlayHistoryEvent> Events { get; } = new List<PlayHistoryEvent>();
        public Task PreloadAsync() => Task.CompletedTask;
        public void RecordPlay(Track track) { }
        public void RecordSkip(Track track) { }
        public Task FlushAsync() => Task.CompletedTask;
    }
}

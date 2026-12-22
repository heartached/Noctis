using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;
using Noctis.Localization;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>Switching the Language picker must relabel the open Settings page at once.</summary>
public class LanguageLiveSwitchTests
{
    private readonly ITestOutputHelper _output;
    public LanguageLiveSwitchTests(ITestOutputHelper output) => _output = output;

    // The culture is reset inside each test, on the Avalonia thread, while the window is still
    // up: resetting from Dispose (another thread) re-labels the bound TextBlocks cross-thread
    // and the next headless Window failed to construct.
    private static void Reset(Window? window)
    {
        Loc.Instance.SetCulture("en");
        window?.Close();
    }

    [AvaloniaFact]
    public async Task PickingFrench_RelabelsTheOpenGeneralPage()
    {
        var root = Path.Combine(Path.GetTempPath(), "NoctisTests", Guid.NewGuid().ToString("N"));
        Window? window = null;
        try
        {
            var vm = new SettingsViewModel(new PersistenceService(root), new FakeLibraryService(), new NoOpPlayHistory());
            await vm.LoadAsync();
            vm.SelectedSettingsTab = SettingsViewModel.TabGeneral;
            var view = new SettingsView { DataContext = vm };
            window = new Window { Width = 920, Height = 720, Content = view };
            window.Show();
            window.UpdateLayout();

            var label = view.GetLogicalDescendants().OfType<TextBlock>().Single(t => t.Text == "Restore last played track");
            var description = view.GetLogicalDescendants().OfType<TextBlock>().Single(t => t.Text == Loc.T("Settings.Desc.General"));
            var englishDescription = description.Text;

            vm.LanguageChoice = vm.LanguageOptions.Single(o => o.Code == "fr");
            window.UpdateLayout();
            _output.WriteLine($"after switch: '{label.Text}' / '{description.Text}' culture={Loc.Instance.Culture.Name}");
            Assert.Equal("Restaurer le dernier titre lu", label.Text);
            Assert.Equal("fr", vm.LanguageChoice!.Code); // survives the picker rebuild
            Assert.Equal("fr", Loc.Instance.Culture.Name);
            // The page description is a cached Loc.T string; it re-reads too (English until Crowdin
            // carries the key, but the property must at least be re-raised without throwing).
            Assert.Equal(Loc.T("Settings.Desc.General"), description.Text);
            _ = englishDescription;
        }
        finally { Reset(window); try { Directory.Delete(root, true); } catch { } }
    }

    [AvaloniaFact]
    public async Task PickingKorean_RelabelsRailAndTitle_ButKeysStayEnglish()
    {
        var root = Path.Combine(Path.GetTempPath(), "NoctisTests", Guid.NewGuid().ToString("N"));
        Window? window = null;
        try
        {
            var vm = new SettingsViewModel(new PersistenceService(root), new FakeLibraryService(), new NoOpPlayHistory());
            await vm.LoadAsync();
            vm.SelectedSettingsTab = SettingsViewModel.TabAccountDevices;
            var view = new SettingsView { DataContext = vm };
            window = new Window { Width = 920, Height = 720, Content = view };
            window.Show();
            window.UpdateLayout();

            var title = view.GetLogicalDescendants().OfType<TextBlock>().Single(t => t.FontSize == 24 && t.Text == "Account & Devices");
            var rail = view.GetLogicalDescendants().OfType<TextBlock>().Single(t => t.Classes.Contains("rail-group") && t.Text == "Connect");
            var entry = view.GetLogicalDescendants().OfType<TextBlock>().Single(t => t.Text == "General" && t.FontSize == 13);

            vm.LanguageChoice = vm.LanguageOptions.Single(o => o.Code == "ko");
            window.UpdateLayout();
            _output.WriteLine($"ko: title '{title.Text}' group '{rail.Text}' entry '{entry.Text}'");
            Assert.Equal("계정 및 기기", title.Text);
            Assert.Equal("연결", rail.Text);
            Assert.Equal("일반", entry.Text);
            // Identity is untouched: tab selection still compares the English constants.
            Assert.Equal(SettingsViewModel.TabAccountDevices, vm.SelectedSettingsTab);
            Assert.Equal(new[] { "App", "Playback", "Library", "Connect", "More" }, vm.SectionGroups.Select(g => g.Name));
            Assert.True(vm.Sections.Single(s => s.Key == SettingsViewModel.TabAccountDevices).IsSelected);
        }
        finally { Reset(window); try { Directory.Delete(root, true); } catch { } }
    }

    /// <summary>Slider readouts the view-model builds with Loc.T ("Center" under Balance, "Off"
    /// under Background Blur) must re-read on a language switch, not only when the slider moves.</summary>
    [AvaloniaFact]
    public async Task PickingRussian_RelabelsBalanceAndBlurReadouts()
    {
        var root = Path.Combine(Path.GetTempPath(), "NoctisTests", Guid.NewGuid().ToString("N"));
        Window? window = null;
        try
        {
            var vm = new SettingsViewModel(new PersistenceService(root), new FakeLibraryService(), new NoOpPlayHistory());
            await vm.LoadAsync();
            vm.BackgroundBlurAmount = 0; // readout "Off"
            var raised = new System.Collections.Generic.List<string?>();
            vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
            Assert.Equal("Center", vm.AudioBalanceLabel);
            Assert.Equal("Off", vm.BackgroundBlurLabel);

            vm.LanguageChoice = vm.LanguageOptions.Single(o => o.Code == "ru");
            _output.WriteLine($"ru: '{vm.AudioBalanceLabel}' / '{vm.BackgroundBlurLabel}'");
            Assert.Equal("Центр", vm.AudioBalanceLabel);
            Assert.Equal("Выкл.", vm.BackgroundBlurLabel);
            Assert.Contains(nameof(SettingsViewModel.AudioBalanceLabel), raised);
            Assert.Contains(nameof(SettingsViewModel.BackgroundBlurLabel), raised);
            Assert.Contains(nameof(SettingsViewModel.ChannelMixNote), raised);
        }
        finally { Reset(window); try { Directory.Delete(root, true); } catch { } }
    }

    /// <summary>Appearance › Artwork: the cache usage line and the quality picker are built with
    /// Loc.T, so they stayed in the old language after a switch until the next restart.</summary>
    [AvaloniaFact]
    public async Task PickingRussian_RelabelsAnimatedArtworkCacheLine_AndQualityPicker()
    {
        var root = Path.Combine(Path.GetTempPath(), "NoctisTests", Guid.NewGuid().ToString("N"));
        try
        {
            var vm = new SettingsViewModel(new PersistenceService(root), new FakeLibraryService(), new NoOpPlayHistory());
            await vm.LoadAsync();
            await vm.RefreshAnimatedArtworkCacheUsageAsync();
            Assert.Contains("used", vm.AnimatedArtworkCacheUsage);
            var quality = vm.SelectedAnimatedArtworkQualityOption!.Value;
            var options = vm.AnimatedArtworkQualityOptions;

            vm.LanguageChoice = vm.LanguageOptions.Single(o => o.Code == "ru");
            _output.WriteLine($"ru: '{vm.AnimatedArtworkCacheUsage}'");
            Assert.StartsWith("Использовано", vm.AnimatedArtworkCacheUsage);
            Assert.NotSame(options, vm.AnimatedArtworkQualityOptions);           // rebuilt in the new language
            Assert.Equal(quality, vm.SelectedAnimatedArtworkQualityOption!.Value); // selection kept
        }
        finally { Reset(null); try { Directory.Delete(root, true); } catch { } }
    }

    /// <summary>Settings › Lyrics › Lyrics Renderer: a stored renderer whose plugin is off reads
    /// "&lt;name&gt; (plugin off)", built with Loc.T; it stayed English after a language switch.</summary>
    [AvaloniaFact]
    public async Task PickingGerman_RelabelsALyricsRendererWhosePluginIsOff()
    {
        var root = Path.Combine(Path.GetTempPath(), "NoctisTests", Guid.NewGuid().ToString("N"));
        try
        {
            var vm = new SettingsViewModel(new PersistenceService(root), new FakeLibraryService(), new NoOpPlayHistory());
            await vm.LoadAsync();
            vm.LyricsRenderer = "dev.test.plugin/Timed Words"; // no plugin host: the choice waits for its plugin
            Assert.Equal("Timed Words (plugin off)", vm.SelectedLyricsRendererOption!.Label);

            vm.LanguageChoice = vm.LanguageOptions.Single(o => o.Code == "de");
            Assert.Equal("Timed Words (Plugin aus)", vm.SelectedLyricsRendererOption!.Label);
            Assert.Equal("dev.test.plugin/Timed Words", vm.SelectedLyricsRendererOption.Key);
        }
        finally { Reset(null); try { Directory.Delete(root, true); } catch { } }
    }

    /// <summary>Lines the Connect and About pages build with Loc.T ("Check for Updates", the
    /// other-computer steps) re-read when the page opens after a switch made on General.</summary>
    [AvaloniaFact]
    public async Task PickingRussian_ThenOpeningAboutOrAccount_RelabelsTheirBuiltLines()
    {
        var root = Path.Combine(Path.GetTempPath(), "NoctisTests", Guid.NewGuid().ToString("N"));
        try
        {
            var vm = new SettingsViewModel(new PersistenceService(root), new FakeLibraryService(), new NoOpPlayHistory());
            await vm.LoadAsync();
            vm.SelectedSettingsTab = SettingsViewModel.TabGeneral;
            var englishCheck = vm.CheckForUpdatesButtonText;
            var englishHelp = vm.ComputerLinkHelp;
            vm.LanguageChoice = vm.LanguageOptions.Single(o => o.Code == "ru");
            var raised = new System.Collections.Generic.List<string?>();
            vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

            // The views only re-read a line when its change is raised, so both are checked:
            // the page tells them, and what they then read is no longer the English text.
            vm.SelectedSettingsTab = SettingsViewModel.TabAbout;
            Assert.Contains(nameof(SettingsViewModel.CheckForUpdatesButtonText), raised);
            Assert.Contains(nameof(SettingsViewModel.UpdateButtonText), raised);
            Assert.NotEqual(englishCheck, vm.CheckForUpdatesButtonText);

            vm.SelectedSettingsTab = SettingsViewModel.TabAccountDevices;
            Assert.Contains(nameof(SettingsViewModel.ComputerLinkHelp), raised);
            Assert.NotEqual(englishHelp, vm.ComputerLinkHelp);
        }
        finally { Reset(null); try { Directory.Delete(root, true); } catch { } }
    }

    [Theory]
    [InlineData("en", "English")]
    [InlineData("es", "Español (Spanish)")]
    [InlineData("ko", "한국어 (Korean)")]
    [InlineData("ru", "Русский (Russian)")]
    [InlineData("tr", "Türkçe (Turkish)")]
    [InlineData("fa", "فارسی (Persian)")]
    [InlineData("nl", "Nederlands (Dutch)")]
    public void LanguageEntries_ShowNativeThenEnglishName(string code, string expected)
        => Assert.Equal(expected, SettingsViewModel.DescribeCulture(code));

    /// <summary>The native name comes from the OS's ICU data, and CLDR spells Simplified
    /// Chinese two ways: "中文（简体）" (Windows' ICU) and "简体中文" (the newer data macOS
    /// ships). Either is the native name; the English one follows it the same way.</summary>
    [Fact]
    public void SimplifiedChinese_ShowsItsNativeThenEnglishName()
        => Assert.Contains(SettingsViewModel.DescribeCulture("zh-Hans"),
            new[] { "中文（简体） (Chinese, Simplified)", "简体中文 (Chinese, Simplified)" });

    private sealed class NoOpPlayHistory : IPlayHistoryService
    {
        public System.Collections.Generic.IReadOnlyList<Noctis.Models.PlayHistoryEvent> Events => Array.Empty<Noctis.Models.PlayHistoryEvent>();
        public Task PreloadAsync() => Task.CompletedTask;
        public void RecordPlay(Noctis.Models.Track track) { }
        public void RecordSkip(Noctis.Models.Track track) { }
        public Task FlushAsync() => Task.CompletedTask;
    }
}

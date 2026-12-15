using Avalonia.Headless.XUnit;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Xunit;

namespace Noctis.Tests;

/// <summary>The "System" theme follows the OS: the chosen dark theme in dark mode, Light otherwise.</summary>
public class SystemThemeTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "NoctisTests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, true); } catch { }
    }

    private sealed class NoOpPlayHistoryService : IPlayHistoryService
    {
        public IReadOnlyList<PlayHistoryEvent> Events => Array.Empty<PlayHistoryEvent>();
        public Task PreloadAsync() => Task.CompletedTask;
        public void RecordPlay(Track track) { }
        public void RecordSkip(Track track) { }
        public Task FlushAsync() => Task.CompletedTask;
    }

    private async Task<(SettingsViewModel vm, PersistenceService persistence)> LoadAsync(AppSettings stored)
    {
        var persistence = new PersistenceService(_root);
        await persistence.SaveSettingsAsync(stored);
        var vm = new SettingsViewModel(persistence, new FakeLibraryService(), new NoOpPlayHistoryService());
        await vm.LoadAsync();
        return (vm, persistence);
    }

    [AvaloniaFact]
    public async Task StoredSystemTheme_IsKept_AndMarksOnlyTheSystemTile()
    {
        var (vm, _) = await LoadAsync(new AppSettings { Theme = "System", SystemDarkTheme = "Midnight" });

        Assert.True(vm.IsSystemTheme);
        Assert.False(vm.IsGrayTheme);
        Assert.Equal("Midnight", vm.SystemDarkTheme);
    }

    [AvaloniaFact]
    public async Task SystemTheme_ResolvesToTheDarkChoiceOrLight_AndSaves()
    {
        var (vm, persistence) = await LoadAsync(new AppSettings { Theme = "Gray", SystemDarkTheme = "Ink" });
        string? applied = null;
        vm.ThemeChanged += (_, key) => applied = key;

        vm.SetSystemThemeCommand.Execute(null);
        await vm.SaveAsync();

        Assert.True(vm.IsSystemTheme);
        Assert.Contains(applied, new[] { "Ink", "Light" });
        Assert.Equal("System", (await persistence.LoadSettingsAsync()).Theme);
    }

    [AvaloniaFact]
    public async Task ChangingTheDarkChoice_ReappliesOnlyWhileSystemIsActive()
    {
        var (vm, persistence) = await LoadAsync(new AppSettings { Theme = "Light" });
        vm.SystemIsLightOverride = () => false; // the OS is in dark mode
        var applied = new List<string>();
        vm.ThemeChanged += (_, key) => applied.Add(key);

        vm.SystemDarkTheme = "Smoke";
        Assert.Empty(applied);

        vm.SetSystemThemeCommand.Execute(null);
        Assert.Equal(new[] { "Smoke" }, applied);
        applied.Clear();
        vm.SystemDarkTheme = "Dark";
        await vm.SaveAsync();

        Assert.Equal(new[] { "Dark" }, applied);
        Assert.Equal("Dark", (await persistence.LoadSettingsAsync()).SystemDarkTheme);
        Assert.Equal("Dark", vm.SelectedSystemDarkThemeOption?.Value);
    }

    /// <summary>The OS flips between dark and light: the app follows. Windows raises the same
    /// event for an accent or wallpaper change, which must not re-theme the app.</summary>
    [AvaloniaFact]
    public async Task TheOsSwitchingMode_ReThemes_ButAnEventWithNoModeChangeDoesNot()
    {
        var (vm, _) = await LoadAsync(new AppSettings { Theme = "Gray", SystemDarkTheme = "Ink" });
        var light = false;
        vm.SystemIsLightOverride = () => light;
        var applied = new List<string>();
        vm.ThemeChanged += (_, key) => applied.Add(key);

        vm.SetSystemThemeCommand.Execute(null);
        Assert.Equal(new[] { "Ink" }, applied);

        vm.OnSystemColorModeChanged(); // accent colour changed: still dark
        Assert.Equal(new[] { "Ink" }, applied);

        light = true;
        vm.OnSystemColorModeChanged();
        Assert.Equal(new[] { "Ink", "Light" }, applied);

        // The dark choice changed while the OS is light: nothing to redraw until dark comes back.
        vm.SystemDarkTheme = "Midnight";
        Assert.Equal(new[] { "Ink", "Light" }, applied);
        light = false;
        vm.OnSystemColorModeChanged();
        Assert.Equal(new[] { "Ink", "Light", "Midnight" }, applied);

        // A theme picked by hand stops the following.
        vm.SetDarkThemeCommand.Execute(null);
        applied.Clear();
        light = true;
        vm.OnSystemColorModeChanged();
        Assert.Empty(applied);
    }

    [AvaloniaFact]
    public async Task TheDarkChoicePicker_ShowsTranslatedNames_AndResetAllPutsGrayBack()
    {
        var (vm, _) = await LoadAsync(new AppSettings { Theme = "System", SystemDarkTheme = "Smoke" });

        Assert.Equal(SettingsViewModel.SystemDarkThemes, vm.SystemDarkThemeOptions.Select(o => o.Value));
        Assert.Equal(Noctis.Localization.Loc.T("Settings.Smoke"), vm.SelectedSystemDarkThemeOption?.Label);
        vm.SelectedSystemDarkThemeOption = null; // a ComboBox does this while its items are rebuilt
        Assert.Equal("Smoke", vm.SystemDarkTheme);

        vm.SelectedSystemDarkThemeOption = vm.SystemDarkThemeOptions.Single(o => o.Value == "Ink");
        Assert.Equal("Ink", vm.SystemDarkTheme);
        Assert.Equal("Gray", new AppSettings().SystemDarkTheme);
    }

    [AvaloniaFact]
    public async Task PickingAManualTheme_StopsFollowingTheSystem()
    {
        var (vm, persistence) = await LoadAsync(new AppSettings { Theme = "System" });

        vm.SetMidnightThemeCommand.Execute(null);
        await vm.SaveAsync();

        Assert.False(vm.IsSystemTheme);
        Assert.Equal("Midnight", (await persistence.LoadSettingsAsync()).Theme);
    }

    [AvaloniaFact]
    public async Task UnknownDarkChoice_FallsBackToGray()
    {
        var (vm, _) = await LoadAsync(new AppSettings { Theme = "System", SystemDarkTheme = "Light" });

        Assert.Equal("Gray", vm.SystemDarkTheme);
    }
}

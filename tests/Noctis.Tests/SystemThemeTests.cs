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
        var applied = new List<string>();
        vm.ThemeChanged += (_, key) => applied.Add(key);

        vm.SystemDarkTheme = "Smoke";
        Assert.Empty(applied);

        vm.SetSystemThemeCommand.Execute(null);
        applied.Clear();
        vm.SystemDarkTheme = "Dark";
        await vm.SaveAsync();

        Assert.Contains(Assert.Single(applied), new[] { "Dark", "Light" });
        Assert.Equal("Dark", (await persistence.LoadSettingsAsync()).SystemDarkTheme);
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

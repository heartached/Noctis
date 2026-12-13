using System.Text.Json;
using Avalonia.Headless.XUnit;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Xunit;

namespace Noctis.Tests;

public class CustomThemePersistenceTests
{
    [Fact]
    public void RoundTrip_PreservesAllFields()
    {
        var settings = new AppSettings
        {
            Theme = "Custom:abc123",
            CustomThemes = new List<CustomThemeDefinition>
            {
                new()
                {
                    Id = "abc123",
                    Name = "My Sunset",
                    BaseMode = "Dark",
                    MainBackgroundHex = "#1A0E14",
                    SidebarBackgroundHex = "#221319",
                    AccentHex = "#FF8547"
                }
            }
        };

        var json = JsonSerializer.Serialize(settings);
        var restored = JsonSerializer.Deserialize<AppSettings>(json)!;

        Assert.Equal("Custom:abc123", restored.Theme);
        Assert.Single(restored.CustomThemes);
        var t = restored.CustomThemes[0];
        Assert.Equal("abc123", t.Id);
        Assert.Equal("My Sunset", t.Name);
        Assert.Equal("Dark", t.BaseMode);
        Assert.Equal("#1A0E14", t.MainBackgroundHex);
        Assert.Equal("#221319", t.SidebarBackgroundHex);
        Assert.Equal("#FF8547", t.AccentHex);
    }

    [Fact]
    public void EmptySettings_HasNoCustomThemes()
    {
        var settings = new AppSettings();
        Assert.NotNull(settings.CustomThemes);
        Assert.Empty(settings.CustomThemes);
    }

    /// <summary>
    /// 12-13: deleting the active custom theme put the accent on Crimson, not the one the user had
    /// before picking the theme. It goes back to that one now, across a restart too, and through a
    /// switch between custom themes; an accent picked while the theme was on is kept.
    /// </summary>
    [AvaloniaFact]
    public async Task DeletingTheActiveTheme_PutsBackTheAccentFromBeforeIt()
    {
        var root = Path.Combine(Path.GetTempPath(), "NoctisTests", "theme-" + Guid.NewGuid().ToString("N"));
        try
        {
            var persistence = new PersistenceService(root);
            await persistence.SaveSettingsAsync(new AppSettings
            {
                AccentPresetName = "Sunset", AccentColorHex = "#FF8547",
                CustomThemes = new List<CustomThemeDefinition>
                {
                    new() { Id = "a", Name = "A", BaseMode = "Dark", MainBackgroundHex = "#101010", SidebarBackgroundHex = "#181818", AccentHex = "#00AAFF" },
                    new() { Id = "b", Name = "B", BaseMode = "Dark", MainBackgroundHex = "#101010", SidebarBackgroundHex = "#181818", AccentHex = "#22CC44" },
                },
            });
            var vm = new SettingsViewModel(persistence, new FakeLibraryService(), new StatisticsNumbersTests.History(Array.Empty<PlayHistoryEvent>()));
            await vm.LoadAsync();
            vm.ApplyCustomThemeCommand.Execute("a");
            vm.ApplyCustomThemeCommand.Execute("b"); // a switch keeps the accent from before both
            Assert.Equal("#22CC44", vm.ActiveAccentHex);
            await vm.SaveAsync();

            var restarted = new SettingsViewModel(persistence, new FakeLibraryService(), new StatisticsNumbersTests.History(Array.Empty<PlayHistoryEvent>()));
            await restarted.LoadAsync();
            restarted.DeleteCustomThemeCommand.Execute("b");
            Assert.Equal(("#FF8547", "Sunset"), (restarted.ActiveAccentHex, restarted.ActiveAccentName));

            // An accent picked while the theme is on stays when the theme goes.
            restarted.ApplyCustomThemeCommand.Execute("a");
            restarted.ApplyAccentPresetCommand.Execute(restarted.AccentSwatches.First(s => s.Name != "Sunset"));
            var picked = (restarted.ActiveAccentHex, restarted.ActiveAccentName);
            restarted.DeleteCustomThemeCommand.Execute("a");
            Assert.Equal(picked, (restarted.ActiveAccentHex, restarted.ActiveAccentName));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void StaleCustomThemeReference_DeserializesCleanly()
    {
        var json = """
        {
            "Theme": "Custom:nonexistent-id",
            "CustomThemes": []
        }
        """;
        var restored = JsonSerializer.Deserialize<AppSettings>(json)!;
        Assert.Equal("Custom:nonexistent-id", restored.Theme);
        Assert.Empty(restored.CustomThemes);
        // The fallback-to-Gray happens at load time in SettingsViewModel (Task 6);
        // this test only confirms the JSON shape stays valid.
    }
}

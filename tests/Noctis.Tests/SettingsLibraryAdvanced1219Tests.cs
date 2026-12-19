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

    private sealed class FakePlayHistory : IPlayHistoryService
    {
        public IReadOnlyList<PlayHistoryEvent> Events { get; } = new List<PlayHistoryEvent>();
        public Task PreloadAsync() => Task.CompletedTask;
        public void RecordPlay(Track track) { }
        public void RecordSkip(Track track) { }
        public Task FlushAsync() => Task.CompletedTask;
    }
}

using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Seen live on 12-19: with the new Pages entry the Settings rail was a few pixels taller than the
/// pop-up (1000 x 720, MainWindow.axaml), so it grew a scrollbar and every row got narrower. The
/// rail's fourteen entries fit the pop-up's height without scrolling.
/// </summary>
public class SettingsRailFits1219Tests : IDisposable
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

    /// <summary>Needs real text heights: does nothing unless NOCTIS_TEST_SKIA=1 (headless text has no height).</summary>
    [AvaloniaFact]
    public async Task Rail_FitsThePopUpHeight_WithoutScrolling()
    {
        if (Environment.GetEnvironmentVariable("NOCTIS_TEST_SKIA") != "1") return;
        EnsureAppStyles();
        Window? window = null;
        try
        {
            var vm = new SettingsViewModel(new PersistenceService(_root), new FakeLibraryService(), new IntegrationTiles1217Tests.NoPlays());
            await vm.LoadAsync();
            var view = new SettingsView { DataContext = vm };
            // The pop-up's own size: MaxWidth 1000, MaxHeight 720.
            window = new Window { Width = 1000, Height = 720, Content = view };
            window.Show();
            Pump(400);

            var railHost = view.FindControl<Panel>("RailHost")!;
            var scroller = railHost.FindAncestorOfType<ScrollViewer>()!;
            Assert.True(vm.Sections.Count >= 14, $"{vm.Sections.Count} rail entries");
            Assert.True(scroller.Extent.Height <= scroller.Viewport.Height + 0.5,
                $"rail is {scroller.Extent.Height:0.#} px tall in a {scroller.Viewport.Height:0.#} px space: it scrolls");
        }
        finally { window?.Close(); }
    }
}

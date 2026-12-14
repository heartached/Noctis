using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-01 perf: a few minutes after the Settings sheet closes, the pages its visits built go back
/// to their start-up state (out of the tree), except the page that was showing; never while the
/// sheet shows, a search is typed or Settings has work running.
/// </summary>
[Collection("MemoryTrim global state")]
public class SettingsReleaseTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "NoctisTests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    private sealed class NoOpPlayHistory : IPlayHistoryService
    {
        public IReadOnlyList<PlayHistoryEvent> Events => Array.Empty<PlayHistoryEvent>();
        public Task PreloadAsync() => Task.CompletedTask;
        public void RecordPlay(Track track) { }
        public void RecordSkip(Track track) { }
        public Task FlushAsync() => Task.CompletedTask;
    }

    private static void Pump()
    {
        for (var i = 0; i < 3; i++) { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); }
        Dispatcher.UIThread.RunJobs();
    }

    private static void EnsureAppStyles()
    {
        var app = Avalonia.Application.Current!;
        if (app.Resources.TryGetResource("HeartFillIcon", null, out _)) return;
        app.Resources["InterSemiBold"] = Avalonia.Media.FontFamily.Default;
        app.Resources.MergedDictionaries.Add(new Avalonia.Markup.Xaml.Styling.ResourceInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Icons.axaml") });
        app.Styles.Add(new Avalonia.Markup.Xaml.Styling.StyleInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Styles.axaml") });
    }

    private async Task<(SettingsViewModel Vm, SettingsView View, Window Window)> MountWithTabsVisited()
    {
        EnsureAppStyles();
        var vm = new SettingsViewModel(new PersistenceService(_root), new FakeLibraryService(), new NoOpPlayHistory());
        await vm.LoadAsync();
        var view = new SettingsView { DataContext = vm };
        var window = new Window { Width = 920, Height = 720, Content = view };
        window.Show();
        foreach (var (tab, _) in SettingsView.TabPanels)
        {
            vm.SelectedSettingsTab = tab;
            Pump();
        }
        vm.SelectedSettingsTab = SettingsViewModel.TabAudio;
        Pump();
        Assert.Empty(view.DeferredTabsForTests);
        return (vm, view, window);
    }

    private static bool InTree(SettingsView view, string tab)
    {
        var name = SettingsView.TabPanels.Single(p => p.Tab == tab).PanelName;
        return view.FindControl<Control>(name)!.Parent is not null;
    }

    [AvaloniaFact]
    public async Task Closed_AfterPagesWereBuilt_MayBeReleased()
    {
        var (vm, view, window) = await MountWithTabsVisited();
        view.IsVisible = false; // the sheet closed
        Assert.Equal(SettingsView.ReleaseOutcome.Release, view.CanRelease());
        window.Close();
    }

    [AvaloniaFact]
    public async Task NothingBuiltBeyondTheShownPage_NothingToRelease()
    {
        var vm = new SettingsViewModel(new PersistenceService(_root), new FakeLibraryService(), new NoOpPlayHistory());
        await vm.LoadAsync();
        var keep = SettingsView.WarmUpEnabled;
        SettingsView.WarmUpEnabled = false;
        try
        {
            var view = new SettingsView { DataContext = vm };
            var window = new Window { Width = 920, Height = 720, Content = view };
            window.Show();
            Pump();
            view.IsVisible = false;
            Assert.Equal(SettingsView.ReleaseOutcome.Nothing, view.CanRelease());
            window.Close();
        }
        finally { SettingsView.WarmUpEnabled = keep; }
    }

    [AvaloniaFact]
    public async Task NotWhileShowing_Searching_Working_OrOnAPluginPage()
    {
        var (vm, view, window) = await MountWithTabsVisited();
        Assert.Equal(SettingsView.ReleaseOutcome.Wait, view.CanRelease()); // the sheet shows

        view.IsVisible = false;
        view.FindControl<TextBox>("SettingsSearchBox")!.Text = "audio";
        Pump();
        Assert.Equal(SettingsView.ReleaseOutcome.Wait, view.CanRelease());
        view.FindControl<TextBox>("SettingsSearchBox")!.Text = "";
        Pump();

        vm.IsScanning = true;
        Assert.Equal(SettingsView.ReleaseOutcome.Wait, view.CanRelease());
        vm.IsScanning = false;
        vm.IsCheckingForUpdate = true;
        Assert.Equal(SettingsView.ReleaseOutcome.Wait, view.CanRelease());
        vm.IsCheckingForUpdate = false;
        vm.IsMediaServerBusy = true;
        Assert.Equal(SettingsView.ReleaseOutcome.Wait, view.CanRelease());
        vm.IsMediaServerBusy = false;

        Assert.Equal(SettingsView.ReleaseOutcome.Release, view.CanRelease());
        window.Close();
    }

    [AvaloniaFact]
    public async Task Timer_AsksForTheReleaseAfterTheClosedTime_AndOpeningStopsIt()
    {
        var keep = SettingsView.ReleaseAfterClosed;
        SettingsView.ReleaseAfterClosed = TimeSpan.FromMilliseconds(60);
        try
        {
            var (_, view, window) = await MountWithTabsVisited();
            var asked = 0;
            view.ReleaseRequested += (_, _) => asked++;
            view.IsVisible = false;

            view.OnSheetClosed();
            view.OnSheetOpened(); // reopened before the time ran out
            await Task.Delay(200);
            Pump();
            Assert.Equal(0, asked);

            view.OnSheetClosed();
            var deadline = Environment.TickCount64 + 3000;
            while (asked == 0 && Environment.TickCount64 < deadline)
            {
                await Task.Delay(20);
                Pump();
            }
            Assert.Equal(1, asked);
            await Task.Delay(200);
            Pump();
            Assert.Equal(1, asked); // once
            window.Close();
        }
        finally
        {
            SettingsView.ReleaseAfterClosed = keep;
        }
    }

    /// <summary>12-13: the release no longer lets the whole view go in one block (489-774 ms in the
    /// headless Debug probe): the visited pages leave the tree one per step, back to their start-up
    /// state, the page that shows on the next open stays, and only then is the view let go. An open
    /// part way through finds a whole view (the pages taken out wait for their visit again).</summary>
    [AvaloniaFact]
    public async Task Timer_TakesThePagesOutOneAStep_ThenAsks()
    {
        var keep = (SettingsView.ReleaseAfterClosed, SettingsView.ReleaseStepGap);
        SettingsView.ReleaseAfterClosed = TimeSpan.FromMilliseconds(40);
        SettingsView.ReleaseStepGap = TimeSpan.FromMilliseconds(150);
        try
        {
            var (_, view, window) = await MountWithTabsVisited();
            var asked = 0;
            var deferredWhenAsked = -1;
            view.ReleaseRequested += (_, _) => { asked++; deferredWhenAsked = view.DeferredTabsForTests.Count; };
            view.IsVisible = false;
            view.OnSheetClosed();

            // Part way: some pages out, not asked yet; reopened, the shown page is there.
            var deadline = Environment.TickCount64 + 3000;
            while (view.DeferredTabsForTests.Count < 2 && Environment.TickCount64 < deadline)
            {
                await Task.Delay(20);
                Pump();
            }
            Assert.InRange(view.DeferredTabsForTests.Count, 2, SettingsView.TabPanels.Length - 2);
            Assert.Equal(0, asked);
            Assert.True(InTree(view, SettingsViewModel.TabAudio));
            view.IsVisible = true;
            view.OnSheetOpened();
            await Task.Delay(300);
            Pump();
            Assert.Equal(0, asked);
            Assert.True(InTree(view, SettingsViewModel.TabAudio));

            // Closed again: the steps go on to the end, then the window is asked once.
            view.IsVisible = false;
            view.OnSheetClosed();
            SettingsView.ReleaseStepGap = TimeSpan.FromMilliseconds(30);
            deadline = Environment.TickCount64 + 5000;
            while (asked == 0 && Environment.TickCount64 < deadline)
            {
                await Task.Delay(20);
                Pump();
            }
            Assert.Equal(1, asked);
            Assert.Equal(SettingsView.TabPanels.Length - 1, deferredWhenAsked);
            Assert.True(InTree(view, SettingsViewModel.TabAudio));
            window.Close();
        }
        finally
        {
            (SettingsView.ReleaseAfterClosed, SettingsView.ReleaseStepGap) = keep;
        }
    }

    [AvaloniaFact]
    public async Task Timer_WaitsWhileWorkRuns_ThenAsks()
    {
        var keep = SettingsView.ReleaseAfterClosed;
        var retry = SettingsView.ReleaseRetry;
        SettingsView.ReleaseAfterClosed = TimeSpan.FromMilliseconds(40);
        SettingsView.ReleaseRetry = TimeSpan.FromMilliseconds(40);
        try
        {
            var (vm, view, window) = await MountWithTabsVisited();
            var asked = 0;
            view.ReleaseRequested += (_, _) => asked++;
            view.IsVisible = false;
            vm.IsDownloadingUpdate = true;
            view.OnSheetClosed();
            await Task.Delay(300);
            Pump();
            Assert.Equal(0, asked);
            vm.IsDownloadingUpdate = false;
            var deadline = Environment.TickCount64 + 3000;
            while (asked == 0 && Environment.TickCount64 < deadline)
            {
                await Task.Delay(20);
                Pump();
            }
            Assert.Equal(1, asked);
            window.Close();
        }
        finally
        {
            SettingsView.ReleaseAfterClosed = keep;
            SettingsView.ReleaseRetry = retry;
        }
    }

    [AvaloniaFact]
    public async Task Timer_WaitsForAQuietMoment_LookingAgain_ThenAsks()
    {
        var keep = (SettingsView.ReleaseAfterClosed, SettingsView.ReleaseRetry);
        SettingsView.ReleaseAfterClosed = TimeSpan.FromMilliseconds(40);
        SettingsView.ReleaseRetry = TimeSpan.FromMilliseconds(40);
        try
        {
            var (_, view, window) = await MountWithTabsVisited();
            var asked = 0;
            var checks = 0;
            var quiet = false;
            view.ReleaseRequested += (_, _) => asked++;
            view.IsQuietMoment = () => { checks++; return quiet; };
            view.IsVisible = false;
            view.OnSheetClosed();
            var deadline = Environment.TickCount64 + 3000;
            while (checks < 3 && Environment.TickCount64 < deadline)
            {
                await Task.Delay(20);
                Pump();
            }
            Assert.True(checks >= 3, "the release did not look again");
            Assert.Equal(0, asked);

            quiet = true;
            deadline = Environment.TickCount64 + 3000;
            while (asked == 0 && Environment.TickCount64 < deadline)
            {
                await Task.Delay(20);
                Pump();
            }
            Assert.Equal(1, asked);
            window.Close();
        }
        finally
        {
            (SettingsView.ReleaseAfterClosed, SettingsView.ReleaseRetry) = keep;
        }
    }

    /// <summary>GitHub #286: with a song playing on the lyrics page no moment is ever quiet, and the closed
    /// sheet's pages stayed for the whole session. After the longest wait the release goes ahead.</summary>
    [AvaloniaFact]
    public async Task Timer_NeverQuiet_ReleasesAfterTheLongestWait()
    {
        var keep = (SettingsView.ReleaseAfterClosed, SettingsView.ReleaseRetry, SettingsView.ReleaseQuietWaitMax, SettingsView.ReleaseStepGap);
        SettingsView.ReleaseAfterClosed = TimeSpan.FromMilliseconds(40);
        SettingsView.ReleaseRetry = TimeSpan.FromMilliseconds(40);
        SettingsView.ReleaseQuietWaitMax = TimeSpan.FromMilliseconds(600);
        SettingsView.ReleaseStepGap = TimeSpan.FromMilliseconds(5);
        try
        {
            var (_, view, window) = await MountWithTabsVisited();
            var asked = 0;
            var checks = 0;
            view.ReleaseRequested += (_, _) => asked++;
            view.IsQuietMoment = () => { checks++; return false; };
            view.IsVisible = false;
            var closedAt = Environment.TickCount64;
            view.OnSheetClosed();
            var deadline = Environment.TickCount64 + 8000;
            long askedAfter = -1;
            while (asked == 0 && Environment.TickCount64 < deadline)
            {
                await Task.Delay(20);
                Pump();
                if (asked > 0) askedAfter = Environment.TickCount64 - closedAt;
            }
            Assert.Equal(1, asked);
            Assert.True(checks >= 3, $"the release did not wait for a quiet moment first ({checks} looks)");
            Assert.True(askedAfter >= 600, $"released after {askedAfter} ms, before the longest wait was over");
            Assert.Equal(SettingsView.ReleaseOutcome.Nothing, view.CanRelease());

            // The next close starts a new wait: the old one does not count.
            asked = 0;
            checks = 0;
            view.OnSheetClosed();
            await Task.Delay(150);
            Pump();
            Assert.Equal(0, asked);
            window.Close();
        }
        finally
        {
            (SettingsView.ReleaseAfterClosed, SettingsView.ReleaseRetry, SettingsView.ReleaseQuietWaitMax, SettingsView.ReleaseStepGap) = keep;
        }
    }

    /// <summary>In the window: the next view is built ahead only at a quiet moment, and opening
    /// Settings before then builds it on the open.</summary>
    [AvaloniaFact]
    public void Window_BuildAhead_WaitsForAQuietMoment()
    {
        var quietKeep = Noctis.Services.MemoryTrim.Quiet;
        Noctis.Services.MemoryTrim.Quiet = TimeSpan.FromHours(1);
        var timing = (SettingsView.ReleaseRetry, MainWindow.SettingsBuildAheadDelay);
        SettingsView.ReleaseRetry = TimeSpan.FromMilliseconds(40);
        MainWindow.SettingsBuildAheadDelay = TimeSpan.FromMilliseconds(40);
        var built = 0;
        try
        {
            using var boot = ArtistAboutSheetTests.Start();
            boot.Window.SettingsLocatorForTests = new Noctis.Controls.CachedViewLocator(new Dictionary<Type, Func<Control>>
            {
                [typeof(SettingsViewModel)] = () => { built++; return new SettingsView(); },
            });
            var quiet = false;
            boot.Window.QuietStateForTests = () => new QuietMoment.State(false, quiet ? TimeSpan.FromMinutes(1) : TimeSpan.Zero,
                false, false, false, false, false, false);
            boot.Vm.OpenSettingsCommand.Execute(null);
            ArtistAboutSheetTests.PumpFor(400);
            boot.Vm.Settings.SelectedSettingsTab = SettingsViewModel.TabAbout;
            ArtistAboutSheetTests.PumpFor(150);
            boot.Vm.CloseSettingsCommand.Execute(null);
            ArtistAboutSheetTests.PumpFor(600);
            var before = built;
            Assert.True(boot.Window.ReleaseSettingsView());
            ArtistAboutSheetTests.PumpFor(400);
            Assert.Equal(before, built); // not a quiet moment: nothing built

            quiet = true;
            ArtistAboutSheetTests.PumpUntil(() => built > before, 3000);
            Assert.Equal(before + 1, built);

            // Released again, then opened before the build ran: the open builds it.
            quiet = false;
            boot.Vm.OpenSettingsCommand.Execute(null);
            ArtistAboutSheetTests.PumpFor(400);
            boot.Vm.Settings.SelectedSettingsTab = SettingsViewModel.TabAudio;
            ArtistAboutSheetTests.PumpFor(150);
            boot.Vm.CloseSettingsCommand.Execute(null);
            ArtistAboutSheetTests.PumpFor(600);
            Assert.True(boot.Window.ReleaseSettingsView());
            var released = built;
            boot.Vm.OpenSettingsCommand.Execute(null);
            ArtistAboutSheetTests.PumpFor(400);
            Assert.Equal(released + 1, built);
            Assert.IsType<SettingsView>(boot.Window.FindControl<ContentControl>("SettingsViewHost")!.Content);
            quiet = true;
            ArtistAboutSheetTests.PumpFor(300);
            Assert.Equal(released + 1, built); // the stopped build-ahead did not build a second one
            boot.Vm.CloseSettingsCommand.Execute(null);
            ArtistAboutSheetTests.PumpFor(400);
        }
        finally
        {
            (SettingsView.ReleaseRetry, MainWindow.SettingsBuildAheadDelay) = timing;
            Noctis.Services.MemoryTrim.Quiet = quietKeep;
        }
    }

    [Fact]
    public void ViewLocator_Forget_BuildsANewView()
    {
        var locator = new Noctis.Controls.CachedViewLocator(new Dictionary<Type, Func<Control>> { [typeof(string)] = () => new Border() });
        var first = locator.Build("a");
        Assert.Same(first, locator.Build("b"));
        locator.Forget(typeof(string));
        Assert.NotSame(first, locator.Build("b"));
    }

    /// <summary>In the window: the released view leaves the sheet and is collected; the sheet
    /// opens again with a new view on the same page.</summary>
    [AvaloniaFact]
    public void Window_ReleasedView_IsCollected_AndTheSheetReopensOnTheSamePage()
    {
        // The release asks MemoryTrim for an idle collection: kept from running in this test run.
        var quiet = Noctis.Services.MemoryTrim.Quiet;
        Noctis.Services.MemoryTrim.Quiet = TimeSpan.FromHours(1);
        try
        {
            ReleasedViewIsCollected();
        }
        finally
        {
            Noctis.Services.MemoryTrim.Quiet = quiet;
        }
    }

    private void ReleasedViewIsCollected()
    {
        using var boot = ArtistAboutSheetTests.Start();
        var vm = boot.Vm;
        var weak = OpenVisitAndRelease(boot);
        for (var i = 0; i < 4 && weak.IsAlive; i++)
        {
            ArtistAboutSheetTests.Pump();
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        if (weak.IsAlive && Environment.GetEnvironmentVariable("NOCTIS_TEST_HOLD") is { Length: > 0 } holdFile)
        {
            File.WriteAllText(holdFile, Environment.ProcessId.ToString());
            System.Threading.Thread.Sleep(150_000);
        }
        Assert.False(weak.IsAlive, "the released Settings view is still held");

        vm.OpenSettingsCommand.Execute(null);
        ArtistAboutSheetTests.PumpFor(400);
        var host = boot.Window.FindControl<ContentControl>("SettingsViewHost")!;
        var next = Assert.IsType<SettingsView>(host.Content);
        Assert.Equal(SettingsViewModel.TabAudio, vm.Settings.SelectedSettingsTab);
        Assert.True(next.FindControl<Control>("AudioTabPanel")!.IsEffectivelyVisible);
        vm.CloseSettingsCommand.Execute(null);
        ArtistAboutSheetTests.PumpFor(400);
    }

    // No inlining: the view must not stay on this frame's stack for the collection above.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static WeakReference OpenVisitAndRelease(ArtistAboutSheetTests.Boot boot)
    {
        var vm = boot.Vm;
        vm.OpenSettingsCommand.Execute(null);
        ArtistAboutSheetTests.PumpFor(400);
        foreach (var tab in new[] { SettingsViewModel.TabAbout, SettingsViewModel.TabIntegrations, SettingsViewModel.TabAudio })
        {
            vm.Settings.SelectedSettingsTab = tab;
            ArtistAboutSheetTests.PumpFor(150);
        }
        vm.CloseSettingsCommand.Execute(null);
        ArtistAboutSheetTests.PumpFor(600);
        var host = boot.Window.FindControl<ContentControl>("SettingsViewHost")!;
        var old = Assert.IsType<SettingsView>(host.Content);
        Assert.Equal(SettingsView.ReleaseOutcome.Release, old.CanRelease());
        Assert.True(boot.Window.ReleaseSettingsView());
        Assert.Null(host.Content);
        return new WeakReference(old);
    }
}

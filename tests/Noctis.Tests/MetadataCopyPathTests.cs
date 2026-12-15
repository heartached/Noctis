using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Models;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Owner 12-07: Edit Info › File, "Copy path": after a click that really put the path on the
/// clipboard, the button's own label changes to "Copied!" with a short fade / slide, holds
/// about 1.5 s and changes back. The button keeps its width; a second click restarts the hold;
/// a failed copy says nothing; closing the window ends the hold.
/// </summary>
public class MetadataCopyPathTests
{
    private readonly ITestOutputHelper _o;
    public MetadataCopyPathTests(ITestOutputHelper o) => _o = o;

    private const string FilePath = "C:/m/does-not-exist/monaco.flac";

    private static MetadataViewModel NewVm()
    {
        var track = new Track
        {
            Id = Guid.NewGuid(), Title = "monaco", Artist = "Bad Bunny", AlbumArtist = "Bad Bunny", Album = "nadie sabe",
            AlbumId = Guid.NewGuid(), TrackNumber = 2, Genre = "Latin", Year = 2023, Duration = TimeSpan.FromSeconds(267),
            FilePath = FilePath,
        };
        var lib = new FakeLibraryService();
        lib.TrackList.Add(track);
        return new MetadataViewModel(track, new SearchPopupsShotsTests.OkTags(), lib, new TestPersistenceService(),
            new FakeAnimatedCoverService(), metadataSearch: new MetadataSearchPanelTests.FakeSearch());
    }

    /// <summary>A hold the test ends by hand (honours cancellation like Task.Delay).</summary>
    private sealed class ManualHolds
    {
        public readonly List<TaskCompletionSource> Started = new();
        public Task Hold(CancellationToken ct)
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Started.Add(tcs);
            return tcs.Task.WaitAsync(ct);
        }
    }

    [Fact]
    public async Task CopyPath_ShowsCopied_UntilTheHoldEnds()
    {
        var vm = NewVm();
        var copied = new List<string>();
        vm.SetPathClipboardText = (_, text) => { copied.Add(text); return Task.FromResult(true); };
        var holds = new ManualHolds();
        vm.PathCopiedHold = holds.Hold;

        Assert.False(vm.IsPathCopied);
        var run = vm.CopyPathCommand.ExecuteAsync(null);
        Assert.Equal(new[] { FilePath }, copied);
        Assert.True(vm.IsPathCopied);
        // The button stays clickable while it says "Copied!" (no greyed-out busy state).
        Assert.True(vm.CopyPathCommand.CanExecute(null));

        holds.Started[0].SetResult();
        await run;
        Assert.False(vm.IsPathCopied);
    }

    [Fact]
    public async Task SecondClick_WhileCopiedShows_RestartsTheHold()
    {
        var vm = NewVm();
        vm.SetPathClipboardText = (_, _) => Task.FromResult(true);
        var holds = new ManualHolds();
        vm.PathCopiedHold = holds.Hold;
        var changes = new List<bool>();
        vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(MetadataViewModel.IsPathCopied)) changes.Add(vm.IsPathCopied); };

        var first = vm.CopyPathCommand.ExecuteAsync(null);
        var second = vm.CopyPathCommand.ExecuteAsync(null);
        Assert.Equal(2, holds.Started.Count);
        await first; // the first hold was cancelled by the second click: it ends without a word
        Assert.True(vm.IsPathCopied);

        // The first hold's end (had it not been cancelled) must not clear the label early.
        holds.Started[0].TrySetResult();
        await Task.Yield();
        Assert.True(vm.IsPathCopied);

        holds.Started[1].SetResult();
        await second;
        Assert.False(vm.IsPathCopied);
        // One "on" and one "off": no flicker between the two clicks.
        Assert.Equal(new[] { true, false }, changes);
    }

    [Fact]
    public async Task FailedCopy_NeverSaysCopied()
    {
        var vm = NewVm();
        var holds = new ManualHolds();
        vm.PathCopiedHold = holds.Hold;

        vm.SetPathClipboardText = (_, _) => Task.FromResult(false);
        await vm.CopyPathCommand.ExecuteAsync(null);
        Assert.False(vm.IsPathCopied);
        Assert.Empty(holds.Started);
    }

    [Fact]
    public async Task NoClipboard_NeverSaysCopied_AndDoesNotThrow()
    {
        var vm = NewVm();
        vm.PathCopiedHold = new ManualHolds().Hold;
        // The real clipboard path: no window, so no clipboard.
        await vm.CopyPathCommand.ExecuteAsync(null);
        Assert.False(vm.IsPathCopied);
    }

    [Fact]
    public async Task EndingTheHold_WhenTheWindowCloses_ClearsItWithoutThrowing()
    {
        var vm = NewVm();
        vm.SetPathClipboardText = (_, _) => Task.FromResult(true);
        var holds = new ManualHolds();
        vm.PathCopiedHold = holds.Hold;

        var run = vm.CopyPathCommand.ExecuteAsync(null);
        Assert.True(vm.IsPathCopied);
        vm.EndPathCopied();
        await run; // the cancelled hold ends quietly
        Assert.False(vm.IsPathCopied);
        vm.EndPathCopied(); // twice is harmless
    }

    private static bool PumpUntil(Func<bool> condition, int budgetMs = 3000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < budgetMs)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            if (condition()) return true;
            Thread.Sleep(5);
        }
        return condition();
    }

    /// <summary>The File page: both labels sit in one cell, so the button keeps its width while
    /// the text swaps (and "Show in folder" next to it does not move); "Copied!" fades in and
    /// "Copy path" out, and back. A closed window ends the hold. Under real Skia with
    /// NOCTIS_COPYPATH_SHOTS=&lt;folder&gt;, a picture of each state.</summary>
    [AvaloniaTheory]
    [InlineData("en")]
    [InlineData("de")]
    [InlineData("ru")]
    [InlineData("ja")]
    public void CopyPathButton_KeepsItsWidth_AndSwapsTheLabel(string language)
    {
        AddToPlaylistDialogTests.EnsureAppStyles();
        Noctis.Localization.Loc.Instance.SetCulture(language);
        var vm = NewVm();
        vm.SetPathClipboardText = (_, _) => Task.FromResult(true);
        var holds = new ManualHolds();
        vm.PathCopiedHold = holds.Hold;
        var win = new MetadataWindow(vm) { RequestedThemeVariant = ThemeVariant.Dark, Width = 1000, Height = 860 };
        try
        {
            win.Show();
            var load = vm.InitializeAsync();
            Assert.True(PumpUntil(() => load.IsCompleted));
            vm.SelectedTabIndex = 8; // File
            Dispatcher.UIThread.RunJobs();

            var button = win.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("copy-path"));
            var labels = button.GetVisualDescendants().OfType<TextBlock>().ToList();
            var copyLabel = labels.Single(t => t.Classes.Contains("copy-label"));
            var copiedLabel = labels.Single(t => t.Classes.Contains("copied-label"));
            // First show: "Copied!" is hidden at once, not fading out from a visible start.
            Assert.Equal(0, copiedLabel.Opacity);
            Assert.Equal(1, copyLabel.Opacity);
            Assert.True(PumpUntil(() => button.Bounds.Width > 0));
            button.BringIntoView();
            PumpUntil(() => false, 100);
            var showInFolder = win.GetVisualDescendants().OfType<Button>()
                .Single(b => ReferenceEquals(b.Command, vm.ShowInFolderCommand));
            var width = button.Bounds.Width;
            var left = button.Bounds.Left;
            var neighbour = showInFolder.Bounds;
            Assert.Equal(Noctis.Localization.Loc.T("Metadata.CopyPath"), AutomationProperties.GetName(button));
            // The button is as wide as the wider of its two labels (plus its padding).
            var widest = Math.Max(copyLabel.DesiredSize.Width, copiedLabel.DesiredSize.Width);
            _o.WriteLine($"{language}: button {width:0.0}, copy {copyLabel.DesiredSize.Width:0.0}, copied {copiedLabel.DesiredSize.Width:0.0}");
            Assert.True(width >= widest + 28 - 0.5, $"button {width} narrower than its widest label {widest} + padding");
            SaveShot(win, $"File page Copy path {language}.png");

            _ = vm.CopyPathCommand.ExecuteAsync(win);
            Assert.True(button.Classes.Contains("copied"));
            Assert.True(PumpUntil(() => copiedLabel.Opacity == 1 && copyLabel.Opacity == 0));
            Assert.Equal(width, button.Bounds.Width, 0.01);
            Assert.Equal(left, button.Bounds.Left, 0.01);
            Assert.Equal(neighbour, showInFolder.Bounds);
            SaveShot(win, $"File page Copied {language}.png");

            holds.Started[0].SetResult();
            Assert.True(PumpUntil(() => !vm.IsPathCopied));
            Assert.True(PumpUntil(() => copiedLabel.Opacity == 0 && copyLabel.Opacity == 1));
            Assert.Equal(width, button.Bounds.Width, 0.01);

            // Closing the window during a hold ends it.
            _ = vm.CopyPathCommand.ExecuteAsync(win);
            Assert.True(vm.IsPathCopied);
            win.Close();
            Assert.True(PumpUntil(() => !vm.IsPathCopied));
        }
        finally
        {
            if (win.IsVisible) win.Close();
            Noctis.Localization.Loc.Instance.SetCulture("en");
        }
    }

    private void SaveShot(Window win, string name)
    {
        var dir = Environment.GetEnvironmentVariable("NOCTIS_COPYPATH_SHOTS");
        if (!HeadlessTestApp.RealRendering || string.IsNullOrEmpty(dir)) return;
        Directory.CreateDirectory(dir);
        for (var i = 0; i < 5; i++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
        var path = Path.Combine(dir, name);
        win.CaptureRenderedFrame()!.Save(path, PngBitmapEncoderOptions.Default);
        _o.WriteLine(path);
    }
}

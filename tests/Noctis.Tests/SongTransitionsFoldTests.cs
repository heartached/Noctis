using System;
using System.IO;
using System.Linq;
using System.Threading;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Controls;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Owner 12-07: Settings › Audio, when Song Transitions is switched off, the TRANSITION STYLE
/// block under it (AutoMix and Crossfade cards, the crossfade duration) closes; switched on, it
/// opens again. Folded, the row is as tall as its header, so the divider and Sound Check sit
/// where they would if the block did not exist.
/// </summary>
public class SongTransitionsFoldTests
{
    private readonly ITestOutputHelper _o;
    public SongTransitionsFoldTests(ITestOutputHelper o) => _o = o;

    private static void Pump(int frames)
    {
        for (var i = 0; i < frames; i++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Thread.Sleep(16);
        }
    }

    /// <summary><paramref name="NextRow"/>: the row under Song Transitions in its card. Sound Check
    /// until layout B (owner 12-19); Analyze Tempo &amp; Key since (Audio › Transitions).</summary>
    private sealed record Parts(Border SongRow, Grid Header, CollapsibleContent Block, Border NextRow);

    private static Parts Find(SettingsView view)
    {
        var toggles = view.GetVisualDescendants().OfType<LottieToggle>().ToList();
        Border RowOf(string key) => toggles
            .Single(t => AutomationProperties.GetName(t) == Noctis.Localization.Loc.T(key))
            .GetVisualAncestors().OfType<Border>().First(b => b.Classes.Contains("setting-row"));
        var songRow = RowOf("Settings.SongTransitions");
        var autoMix = view.GetLogicalDescendants().OfType<RadioButton>()
            .Single(r => r.GroupName == "TransitionStyle" && AutomationProperties.GetName(r) == Noctis.Localization.Loc.T("Settings.AutoMix"));
        var block = autoMix.GetLogicalAncestors().OfType<CollapsibleContent>().First();
        var header = block.GetLogicalSiblings().OfType<Grid>().Single();
        return new Parts(songRow, header, block, RowOf("Settings.AnalyzeTempoKey"));
    }

    private static (SettingsViewModel vm, SettingsView view, Window window) Open(bool transitionsOn)
    {
        AddToPlaylistDialogTests.EnsureAppStyles();
        var vm = new SettingsViewModel(new TestPersistenceService(), new FakeLibraryService(), new FakeHistoryLog());
        vm.SongTransitionsEnabled = transitionsOn;
        vm.ShowSettingsTab(SettingsViewModel.TabAudio, SettingsViewModel.SubAudioTransitions);
        var view = new SettingsView { DataContext = vm };
        var window = new Window { Width = 920, Height = 900, Content = view };
        window.Show();
        return (vm, view, window);
    }

    [AvaloniaFact]
    public void SwitchOff_FoldsTheBlock_AndSoundCheckSitsRightUnderTheHeader_SwitchOn_OpensIt()
    {
        var (vm, view, window) = Open(transitionsOn: true);
        try
        {
            Pump(20);
            var p = Find(view);
            var pad = p.SongRow.Padding.Top + p.SongRow.Padding.Bottom + p.SongRow.BorderThickness.Top + p.SongRow.BorderThickness.Bottom;
            Assert.True(p.Block.IsOpen);
            Assert.True(p.Block.Bounds.Height > 100, $"open block only {p.Block.Bounds.Height} tall");
            var openRow = p.SongRow.Bounds.Height;
            // Open: the 14 px gap under the header is kept (it lives on the block's margin now).
            var blockTop = p.Block.TranslatePoint(default, p.SongRow)!.Value.Y;
            var headerBottom = p.Header.TranslatePoint(default, p.SongRow)!.Value.Y + p.Header.Bounds.Height;
            _o.WriteLine($"open: row {openRow:0.0}, block {p.Block.Bounds.Height:0.0}, header ends {headerBottom:0.0}, block starts {blockTop:0.0}");
            Assert.Equal(headerBottom, blockTop, 0.5);

            vm.SongTransitionsEnabled = false;
            Pump(40);
            Assert.False(p.Block.IsOpen);
            Assert.Equal(0, p.Block.Reveal, 3);
            Assert.False(p.Block.IsVisible); // at rest shut: not laid out, not in search
            _o.WriteLine($"off: row {p.SongRow.Bounds.Height:0.0} = header {p.Header.Bounds.Height:0.0} + pad {pad:0.0}");
            // No dead gap: the row is its header plus its padding, and Sound Check follows it
            // with the same zero gap every row in the card has.
            Assert.Equal(p.Header.Bounds.Height + pad, p.SongRow.Bounds.Height, 0.5);
            Assert.Equal(p.SongRow.Bounds.Bottom, p.NextRow.Bounds.Top, 0.5);

            vm.SongTransitionsEnabled = true;
            Pump(40);
            Assert.True(p.Block.IsVisible);
            Assert.Equal(1, p.Block.Reveal, 3);
            Assert.Equal(openRow, p.SongRow.Bounds.Height, 0.5);
            Assert.Equal(p.SongRow.Bounds.Bottom, p.NextRow.Bounds.Top, 0.5);
            Assert.True(p.Block.GetLogicalDescendants().OfType<RadioButton>().All(r => r.IsEffectivelyVisible && r.IsEffectivelyEnabled));

            SaveShot(window, view, "Audio Song Transitions on.png");
            vm.SongTransitionsEnabled = false;
            Pump(40);
            SaveShot(window, view, "Audio Song Transitions off.png");

            // Search (12-13): the words of this shut block still find its card, whose own switch
            // opens it ("AutoMix" and "Crossfade" found nothing while Song Transitions was off).
            var box = view.FindControl<TextBox>("SettingsSearchBox")!;
            var word = Noctis.Localization.Loc.T("Settings.AutoMix");
            box.Text = word;
            Pump(2);
            Assert.Contains(view.SearchIndexForTests!.Query(word), e => e.Card.GetLogicalDescendants().Contains(p.Block));
            vm.SongTransitionsEnabled = true;
            Pump(40);
            Assert.Contains(view.SearchIndexForTests!.Query(word), e => e.Card.GetLogicalDescendants().Contains(p.Block));
            box.Text = string.Empty;
        }
        finally { window.Close(); }
    }

    /// <summary>Opening Settings with the switch already off: the block is shut from the first
    /// frame, no fold playing on open.</summary>
    [AvaloniaFact]
    public void AlreadyOff_OpensShut_WithoutAFold()
    {
        var (_, view, window) = Open(transitionsOn: false);
        try
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var p = Find(view);
            Assert.False(p.Block.IsOpen);
            Assert.Equal(0, p.Block.GetBaseValue(CollapsibleContent.RevealProperty).Value, 3);
            Assert.Equal(0, p.Block.Reveal, 3);
            Pump(3);
            Assert.Equal(0, p.Block.Reveal, 3);
            Assert.False(p.Block.IsVisible);
            Assert.Equal(p.SongRow.Bounds.Bottom, p.NextRow.Bounds.Top, 0.5);
        }
        finally { window.Close(); }
    }

    private void SaveShot(Window window, SettingsView view, string name)
    {
        var dir = Environment.GetEnvironmentVariable("NOCTIS_TRANSITIONS_SHOTS");
        if (!HeadlessTestApp.RealRendering || string.IsNullOrEmpty(dir)) return;
        Directory.CreateDirectory(dir);
        Pump(5);
        var path = Path.Combine(dir, name);
        window.CaptureRenderedFrame()!.Save(path);
        _o.WriteLine(path);
    }
}

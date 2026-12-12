using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Models;
using Noctis.Services;
using Noctis.Services.Lyrics;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Owner 12-12: Fetch lyrics gets the other pop-ups' header: the run's action is the round check
/// and the X closes, both at the top; nothing at the bottom before a run (no "Ready."), and the
/// subtitle is one short line instead of three sentences with "kept." wrapping alone.
/// </summary>
public class BulkLyricsHeader1212Tests
{
    private sealed class HeldService : ILyricsBulkService
    {
        public readonly TaskCompletionSource<LyricsBulkSummary> Release = new();
        public Task<LyricsBulkSummary> FetchAsync(IReadOnlyList<Track> tracks, IProgress<LyricsBulkProgress>? progress, CancellationToken ct)
            => Release.Task;
        public Task<int> RemoveAsync(IReadOnlyList<Track> tracks, IProgress<LyricsBulkProgress>? progress, CancellationToken ct) => Task.FromResult(0);
    }

    private static AppSettings Sidecar() => new()
    {
        LyricsSaveTarget = LyricsSaveTarget.Sidecar.ToString(),
        LyricsPreferredType = LyricsPreferredType.WordSynced.ToString(),
    };

    private static T Named<T>(Window win, string name) where T : Control =>
        win.GetVisualDescendants().OfType<T>().Single(c => c.Name == name);

    /// <summary>Plain Buttons the user can see (CheckBox is a Button too in Avalonia: left out).</summary>
    private static List<Button> VisibleButtons(Window win) =>
        win.GetVisualDescendants().OfType<Button>().Where(b => b.GetType() == typeof(Button) && b.IsEffectivelyVisible).ToList();

    [AvaloniaFact]
    public void BeforeARun_CheckAndXAtTheTop_NoFooter_OneLineSubtitle()
    {
        var vm = new BulkLyricsViewModel(new[] { new Track { Title = "Janice STFU", Artist = "Drake" } },
            new HeldService(), remove: false, settings: Sidecar());
        Assert.Equal("Word-synced lyrics when possible, saved next to your songs", vm.SubtitleText);
        Assert.Equal(string.Empty, vm.StatusMessage);

        var win = new BulkLyricsDialog(vm);
        win.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var actions = Named<StackPanel>(win, "HeaderActions");
            Assert.Equal(new[] { "StartButton", "CloseButton" }, VisibleButtons(win).Select(b => b.Name).ToArray());
            Assert.All(VisibleButtons(win), b => Assert.Same(actions, b.Parent));

            var start = Named<Button>(win, "StartButton");
            Assert.Contains("pill-round", start.Classes);
            Assert.True(start.IsEffectivelyEnabled);
            Assert.Equal("Fetch", ToolTip.GetTip(start));
            var close = Named<Button>(win, "CloseButton");
            Assert.Contains("pill-secondary", close.Classes);
            Assert.DoesNotContain("pill-primary", close.Classes);
RoundGlyphCentring1212Tests.AssertRoundButtonsHaveHoverRoom(win); // owner 12-12: hovered, the circles keep their sides

            // Nothing at the bottom before a run, and no "Ready." anywhere.
            Assert.False(Named<Border>(win, "Footer").IsEffectivelyVisible);
            Assert.DoesNotContain(win.GetVisualDescendants().OfType<TextBlock>(),
                t => t.IsEffectivelyVisible && t.Text == "Ready.");
        }
        finally { win.Close(); }
    }

    /// <summary>Every "finds / saves" pair is one short line: at most 70 characters in English
    /// (the old three sentences ran to 95 and wrapped "kept." onto a line of its own).</summary>
    [AvaloniaFact]
    public void TheSubtitle_IsOneShortSentence_ForEverySetting()
    {
        foreach (var type in Enum.GetValues<LyricsPreferredType>())
            foreach (var target in Enum.GetValues<LyricsSaveTarget>())
            {
                var text = BulkLyricsViewModel.FetchSubtitle(type, target);
                Assert.True(text.Length <= 70, $"{type}/{target}: \"{text}\" is {text.Length} characters");
                Assert.DoesNotContain(".", text);
            }
    }

    [AvaloniaFact]
    public void WhileRunning_StopReplacesTheCheck_ThenTheXIsAloneInTheAccent()
    {
        var service = new HeldService();
        var vm = new BulkLyricsViewModel(new[] { new Track { Title = "Janice STFU", Artist = "Drake" } },
            service, remove: false, settings: Sidecar());
        var win = new BulkLyricsDialog(vm);
        win.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var run = vm.StartCommand.ExecuteAsync(null);
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.IsRunning);
            Assert.Equal(new[] { "StopButton", "CloseButton" }, VisibleButtons(win).Select(b => b.Name).ToArray());
            Assert.True(Named<Border>(win, "Footer").IsEffectivelyVisible);
            Assert.Equal(vm.CloseText, ToolTip.GetTip(Named<Button>(win, "CloseButton")));

            service.Release.SetResult(new LyricsBulkSummary(1, 0, 0, 0, 0));
            for (var i = 0; i < 50 && !run.IsCompleted; i++) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(10); }
            Dispatcher.UIThread.RunJobs();
            Assert.True(run.IsCompleted);
            Assert.Equal(new[] { "CloseButton" }, VisibleButtons(win).Select(b => b.Name).ToArray());
            var close = Named<Button>(win, "CloseButton");
            Assert.Contains("pill-primary", close.Classes);
            Assert.DoesNotContain("pill-secondary", close.Classes);
            Assert.True(Named<Border>(win, "Footer").IsEffectivelyVisible);
            Assert.False(string.IsNullOrEmpty(vm.StatusMessage));
        }
        finally { win.Close(); }
    }
}

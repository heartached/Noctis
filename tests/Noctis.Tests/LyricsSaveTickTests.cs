using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Models;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Owner 12-16: Save Lyrics to File says "Saved" on the menu row that was clicked (label and
/// icon change, the menu closes a moment later), not in a line of text on the lyrics page.
/// </summary>
[Collection("ArtistCredit global configuration")]
public class LyricsSaveTickTests
{
    private static (Window Win, PlaybackBarView Bar, PlayerViewModel Player, MenuFlyout Menu, MenuItem Lrc, MenuItem Ttml) Open(
        Action<PlayerViewModel>? save = null)
    {
        AddToPlaylistDialogTests.EnsureAppStyles();
        var player = new PlayerViewModel(new FakeAudioPlayer(), new FakeLibraryService(),
            new TestPersistenceService(), new FakeAnimatedCoverService())
        {
            CurrentTrack = new Track { Id = Guid.NewGuid(), Title = "Work", Artist = "Rihanna", Album = "ANTI",
                AlbumId = Guid.NewGuid(), Duration = TimeSpan.FromSeconds(200), FilePath = "C:/m/work.mp3" },
            LyricsSaveTickHold = TimeSpan.FromMilliseconds(900),
        };
        player.SetLyricsPageActions(() => { }, () => { }, () => { }, () => { }, () => { }, true, false, true, true,
            saveLyrics: () => save?.Invoke(player), canSaveLyrics: true, saveLyricsTtml: () => save?.Invoke(player), canSaveLyricsTtml: true);
        var bar = new PlaybackBarView { DataContext = player, CompactWhenLyricsPageActive = false };
        var win = new Window { Width = 1100, Height = 800, Content = bar, RequestedThemeVariant = ThemeVariant.Dark, Background = Brushes.Black };
        win.Show();
        Dispatcher.UIThread.RunJobs();
        var menu = Assert.IsType<MenuFlyout>(bar.FindControl<Button>("OptionsButton")!.Flyout);
        menu.ShowAt(bar);
        Dispatcher.UIThread.RunJobs();

        var lyrics = menu.Items.OfType<MenuItem>().Single(m => m.Items.Contains(bar.FindControl<MenuItem>("EditLyricsMenuItem")));
        lyrics.IsSubMenuOpen = true;
        Dispatcher.UIThread.RunJobs();
        var saveMenu = lyrics.Items.OfType<MenuItem>().Single(m => m.Items.OfType<MenuItem>().Any(r => r.Classes.Contains("save-tick")));
        saveMenu.IsSubMenuOpen = true;
        Dispatcher.UIThread.RunJobs();
        var rows = saveMenu.Items.OfType<MenuItem>().ToList();
        return (win, bar, player, menu, rows[0], rows[1]);
    }

    /// <summary>What the lyrics page does on a save that worked: the step, then the reload that ends the offer.</summary>
    private static void SaveWorked(PlayerViewModel p, bool ttml)
    {
        p.OnLyricsSaveStep(LyricsSaveStep.Saved, ttml);
        p.UpdateLyricsPageState(true, false, true, true, canSaveLyrics: false, canSaveLyricsTtml: false);
        p.OnLyricsSaveStep(LyricsSaveStep.Ended, ttml);
    }

    private static TextBlock Label(MenuItem row, string cls) =>
        ((Panel)row.Header!).Children.OfType<TextBlock>().Single(t => t.Classes.Contains(cls));

    /// <summary>The menu fades out: the window may only go once it is gone.</summary>
    private static async Task CloseAsync(Window win, MenuFlyout menu)
    {
        menu.Hide();
        await WaitAsync(() => !menu.IsOpen);
        win.Close();
    }

    private static async Task WaitAsync(Func<bool> done, int ms = 5000)
    {
        var until = Environment.TickCount64 + ms;
        while (!done() && Environment.TickCount64 < until)
        {
            await Task.Delay(15);
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClickedRow_StaysAndSaysSaved_ThenTheMenuCloses(bool ttml)
    {
        var (win, _, player, menu, lrc, ttmlRow) = Open(p => SaveWorked(p, ttml));
        try
        {
            var row = ttml ? ttmlRow : lrc;
            var other = ttml ? lrc : ttmlRow;
            await ShotAsync(row, $"{(ttml ? "ttml" : "lrc")} before");
            row.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Dispatcher.UIThread.RunJobs();

            // The lyrics can't be saved again now, yet the row and its submenu are still there.
            Assert.False(player.CanSaveLyricsToFile);
            Assert.True(menu.IsOpen);
            Assert.True(row.IsVisible);
            Assert.True(row.IsEffectivelyEnabled);
            Assert.True(((MenuItem)row.Parent!).IsVisible);
            // The other row does not vanish or dim either: the menu must not jump.
            Assert.True(other.IsVisible);
            Assert.True(other.IsEffectivelyEnabled);
            Assert.Contains("ticked", row.Classes);
            Assert.DoesNotContain("ticked", other.Classes);
            await WaitAsync(() => Label(row, "tick-on").Opacity > 0.95 && Label(row, "tick-off").Opacity < 0.05);
            Assert.True(Label(row, "tick-on").Opacity > 0.95);
            Assert.True(Label(row, "tick-off").Opacity < 0.05);
            await ShotAsync(row, $"{(ttml ? "ttml" : "lrc")} saved");

            await WaitAsync(() => !menu.IsOpen && player.LyricsSaveTick == LyricsSaveTick.None);
            Assert.False(menu.IsOpen);
            Assert.Equal(LyricsSaveTick.None, player.LyricsSaveTick);
            Assert.False(player.HasSaveLyricsMenu);
        }
        finally { await CloseAsync(win, menu); }
    }

    [AvaloniaFact]
    public async Task AQuestionBeforeReplacing_ClosesTheMenu_AndTheDotsButtonSaysSaved()
    {
        var (win, bar, player, menu, _, _) = Open();
        try
        {
            player.OnLyricsSaveStep(LyricsSaveStep.Asking, asTtml: true);
            await WaitAsync(() => !player.IsOptionsMenuOpen);
            Assert.False(player.IsOptionsMenuOpen);

            SaveWorked(player, ttml: true);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(LyricsSaveTick.Button, player.LyricsSaveTick);
            Assert.Contains("ticked", bar.FindControl<Button>("OptionsButton")!.Classes);
        }
        finally { await CloseAsync(win, menu); }
    }

    [AvaloniaFact]
    public async Task ASaveThatDidNotWork_ClosesTheMenu_WithoutATick()
    {
        var (win, _, player, menu, _, _) = Open();
        try
        {
            player.OnLyricsSaveStep(LyricsSaveStep.Ended, asTtml: false);
            await WaitAsync(() => !player.IsOptionsMenuOpen);
            Assert.False(player.IsOptionsMenuOpen);
            Assert.Equal(LyricsSaveTick.None, player.LyricsSaveTick);
        }
        finally { await CloseAsync(win, menu); }
    }

    [AvaloniaFact]
    public async Task LeavingTheLyricsPage_EndsTheTick()
    {
        var (win, _, player, menu, _, _) = Open();
        try
        {
            SaveWorked(player, ttml: false);
            player.ClearLyricsPageActions();
            Assert.Equal(LyricsSaveTick.None, player.LyricsSaveTick);
            Assert.False(player.HasSaveLyricsMenu);
        }
        finally { await CloseAsync(win, menu); }
    }

    /// <summary>With NOCTIS_TEST_SKIA=1 and NOCTIS_SHOTS=folder, saves what the row looks like.</summary>
    private static async Task ShotAsync(MenuItem row, string name)
    {
        if (Environment.GetEnvironmentVariable("NOCTIS_SHOTS") is not { Length: > 0 } dir) return;
        await WaitAsync(() => false, 450);
        TopLevel.GetTopLevel(row)?.CaptureRenderedFrame()?.Save(Path.Combine(dir, name + ".png"));
    }
}

using System.Diagnostics;
using System.Xml.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Controls;
using Noctis.Models;
using Noctis.Services;
using Noctis.Services.Server;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Owner 12-09, Settings → Account: Change password opens a pill pop-up with the blurred app
/// behind instead of folding open in the card; Change password and Delete sit on the right of
/// the name's row (no line and second row under it); the email and "Since …" sit in the name's
/// box, under the name.
/// </summary>
public class ChangePasswordPopUp1209Tests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "NoctisTests", Guid.NewGuid().ToString("N"));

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

    private static void EnsureAppStyles()
    {
        var app = Application.Current!;
        if (app.Resources.TryGetResource("HeartFillIcon", null, out _)) return;
        app.Resources["InterSemiBold"] = FontFamily.Default;
        app.Resources.MergedDictionaries.Add(new Avalonia.Markup.Xaml.Styling.ResourceInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Icons.axaml") });
        app.Styles.Add(new Avalonia.Markup.Xaml.Styling.StyleInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Styles.axaml") });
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
        Dispatcher.UIThread.RunJobs();
        return condition();
    }

    private async Task<SettingsViewModel> WithAccount()
    {
        var persistence = new PersistenceService(_root);
        new ServerUserStore(Path.Combine(persistence.DataDirectory, "server", "users.db")).Create("me@example.com", "correct horse", isAdmin: true);
        var vm = new SettingsViewModel(persistence, new FakeLibraryService(), new NoOpPlayHistoryService());
        await vm.LoadAsync();
        return vm;
    }

    [AvaloniaFact]
    public async Task ChangePassword_OpensThePopUp_WithAFreshBox()
    {
        Assert.SkipUnless(AccountFeatures.Enabled, "account features are parked (AccountFeatures off)");
        var vm = await WithAccount();
        var opened = 0;
        vm.ShowChangePasswordDialog = _ => { opened++; return Task.CompletedTask; };
        vm.ChangePasswordValue = "left over";
        vm.TogglePasswordRevealCommand.Execute(null);

        vm.ToggleChangePasswordCommand.Execute(null);

        Assert.Equal(1, opened);
        Assert.True(vm.IsChangePasswordVisible);
        Assert.Equal(string.Empty, vm.ChangePasswordValue);
        Assert.False(vm.IsPasswordRevealed);
    }

    [AvaloniaFact]
    public async Task PopUp_SaveChangesThePassword_AndCloses_CancelDropsTheTyping()
    {
        Assert.SkipUnless(AccountFeatures.Enabled, "account features are parked (AccountFeatures off)");
        EnsureAppStyles();
        var vm = await WithAccount();
        var users = new ServerUserStore(Path.Combine(new PersistenceService(_root).DataDirectory, "server", "users.db"));

        // X (owner 12-11: no footer): with something typed it asks first; Discard closes, the
        // typed password is gone, nothing changed.
        vm.ShowChangePasswordDialog = _ => Task.CompletedTask;
        vm.ToggleChangePasswordCommand.Execute(null);
        var win = new ChangePasswordDialog(vm) { RequestedThemeVariant = ThemeVariant.Dark, Width = 1000, Height = 760 };
        win.Show();
        Assert.True(PumpUntil(() => win.GetVisualDescendants().OfType<PillDialogHost>().Any()));
        vm.ChangePasswordValue = "half typed";
        win.FindControl<Button>("CloseButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.True(win.IsDiscardQuestionOpen);
        Assert.True(win.IsVisible);
        win.FindControl<DiscardQuestion>("DiscardQuestion")!.FindControl<Button>("DiscardButton")!
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.True(PumpUntil(() => !win.IsVisible), "Discard should close the pop-up");
        Assert.False(vm.IsChangePasswordVisible);
        Assert.Equal(string.Empty, vm.ChangePasswordValue);
        Assert.NotNull(users.Verify("me@example.com", "correct horse"));

        // Save: the password changes and the pop-up closes by itself.
        vm.ToggleChangePasswordCommand.Execute(null);
        var win2 = new ChangePasswordDialog(vm) { RequestedThemeVariant = ThemeVariant.Dark, Width = 1000, Height = 760 };
        win2.Show();
        Assert.True(PumpUntil(() => win2.GetVisualDescendants().OfType<PillDialogHost>().Any()));
        vm.ChangePasswordValue = "battery staple";
        var save = win2.FindControl<Button>("SaveButton")!;
RoundGlyphCentring1212Tests.AssertRoundButtonsHaveHoverRoom(win2); // owner 12-12: hovered, the circles keep their sides
        save.Command!.Execute(save.CommandParameter);
        Assert.True(PumpUntil(() => !win2.IsVisible), "a saved password should close the pop-up");
        Assert.NotNull(users.Verify("me@example.com", "battery staple"));
        Assert.Null(users.Verify("me@example.com", "correct horse"));
    }

    [AvaloniaFact]
    public async Task PopUp_TooShortPassword_StaysOpen_AndSaysWhy()
    {
        Assert.SkipUnless(AccountFeatures.Enabled, "account features are parked (AccountFeatures off)");
        EnsureAppStyles();
        var vm = await WithAccount();
        vm.ShowChangePasswordDialog = _ => Task.CompletedTask;
        vm.ToggleChangePasswordCommand.Execute(null);
        var win = new ChangePasswordDialog(vm) { RequestedThemeVariant = ThemeVariant.Dark, Width = 1000, Height = 760 };
        win.Show();
        try
        {
            Assert.True(PumpUntil(() => win.GetVisualDescendants().OfType<PillDialogHost>().Any()));
            win.UpdateLayout();
            // The eye sits in the box, shown, with a glyph that reads on the box.
            var eye = win.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("account-icon-btn"));
            var glyph = eye.GetVisualDescendants().OfType<PathIcon>().First(i => i.IsEffectivelyVisible);
            Assert.True(eye.IsEffectivelyVisible && eye.Bounds.Width > 20 && glyph.Bounds.Width > 10,
                $"eye {eye.Bounds} visible={eye.IsEffectivelyVisible} glyph {glyph.Bounds}");
            // 12-09 live: the eye's shape lived in SettingsView's resources only, so here it had
            // no Data and drew an empty button (the size check above still passed).
            Assert.NotNull(glyph.Data);
            var fg = ((ISolidColorBrush)glyph.Foreground!).Color;
            Assert.True(fg.R > 0x99 && fg.A > 0x99, $"eye glyph colour {fg}");
            vm.ChangePasswordValue = "short";
            vm.ChangePrimaryPasswordCommand.Execute(null);
            PumpUntil(() => false, 150);
            Assert.True(win.IsVisible);
            var error = win.FindControl<TextBlock>("ErrorText")!;
            Assert.True(error.IsVisible);
            Assert.False(string.IsNullOrEmpty(error.Text));
        }
        finally
        {
            win.Close();
            PumpUntil(() => !win.IsVisible);
        }
    }

    /// <summary>Owner 12-16: "Since November 2…" was cut off beside the email. Name, email and date
    /// stand under each other, centred in the box, the date whole at every width.</summary>
    [AvaloniaTheory]
    [InlineData(1400, "en")]
    [InlineData(820, "en")]
    [InlineData(820, "de")]
    public async Task AccountCard_DateIsWhole_AndTheLinesAreCentred(double width, string culture)
    {
        Assert.SkipUnless(AccountFeatures.Enabled, "account features are parked (AccountFeatures off)");
        EnsureAppStyles();
        var vm = await WithAccount();
        Localization.Loc.Instance.SetCulture(culture); // after the load, which applies the saved language
        vm.ProfileName = "heartached";
        var view = new SettingsView { DataContext = vm };
        var win = new Window { Width = width, Height = 900, Content = view, RequestedThemeVariant = ThemeVariant.Dark, Background = Brushes.Black };
        try
        {
            win.Show();
            vm.SelectedSettingsTab = SettingsViewModel.TabAccountDevices;
            Assert.True(PumpUntil(() => view.FindControl<StackPanel>("AccountIdentityLine") is { IsEffectivelyVisible: true, Bounds.Height: > 20 }));
            PumpUntil(() => false, 500);
            var box = view.FindControl<Border>("ProfileBox")!;
            var lines = view.FindControl<StackPanel>("AccountIdentityLine")!.Children.Cast<TextBlock>().ToList();
            Assert.Equal(new[] { vm.PrimaryAccountName, vm.PrimaryAccountSince }, lines.Select(l => l.Text));
            var date = lines[1];
            Assert.StartsWith(culture == "de" ? "Seit " : "Since ", date.Text);
            Assert.False(date.TextLayout.TextLines.Any(l => l.HasCollapsed));
            foreach (var line in lines)
            {
                var mid = line.TranslatePoint(new Point(line.Bounds.Width / 2, 0), box)!.Value.X;
                Assert.InRange(mid, box.Bounds.Width / 2 - 1.5, box.Bounds.Width / 2 + 1.5);
            }
            Assert.Equal(TextAlignment.Center, box.GetVisualDescendants().OfType<TextBox>().Single().TextAlignment);
            if (Environment.GetEnvironmentVariable("NOCTIS_SHOTS") is { Length: > 0 } dir)
                win.CaptureRenderedFrame()?.Save(Path.Combine(dir, $"account {width} {culture}.png"));
        }
        finally { Localization.Loc.Instance.SetCulture("en"); win.Close(); }
    }

    [Fact]
    public void AccountCard_ActionsBesideTheName_EmailInTheNameBox_NoInlineForm()
    {
        var path = Path.Combine(RepoRoot(), "src", "Noctis", "Views", "SettingsView.axaml");
        var doc = XDocument.Load(path);
        var x = XNamespace.Get("http://schemas.microsoft.com/winfx/2006/xaml");
        XElement Named(string name) => doc.Descendants().Single(e => (string?)e.Attribute(x + "Name") == name);

        // The email line lives inside the name's box.
        var box = Named("ProfileBox");
        Assert.Contains(box.Descendants(), e => (string?)e.Attribute(x + "Name") == "AccountIdentityLine");
        Assert.Contains(box.Descendants(), e => e.Name.LocalName == "TextBox" && ((string?)e.Attribute("Classes"))?.Contains("profile-name") == true);

        // Change password and Delete share the name's row (the box's Grid), on its right.
        var actions = Named("AccountActions");
        var row = box.Ancestors().First(a => a.Name.LocalName == "Grid");
        Assert.Contains(row.Descendants(), e => e == actions);
        Assert.Equal("2", (string?)actions.Ancestors().First(a => a.Attribute("Grid.Column") != null).Attribute("Grid.Column"));

        // No inline change-password form left in the card: one ChangePrimaryPassword binding
        // would mean a second box for the password.
        Assert.DoesNotContain(doc.Descendants(), e => (string?)e.Attribute("Command") == "{Binding ChangePrimaryPasswordCommand}");
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Noctis.sln")) && !Directory.Exists(Path.Combine(dir.FullName, "src", "Noctis")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repo root not found");
    }
}

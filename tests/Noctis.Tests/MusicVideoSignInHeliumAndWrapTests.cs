using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services.YouTube;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Discord 12-01 (06:25, v1.7.4): "No i get this message everytime" with a picture of the Music
/// Video dialog: "Couldn't read your YouTube sign-in from Brave. Close Brave c…", and "my browser
/// is Helium".
/// <list type="bullet">
/// <item>The dialog's status lines were trimmed to one line, so the advice at the end of a sign-in
/// failure never showed. They wrap now.</item>
/// <item>Helium is a browser of its own in Settings: yt-dlp does not know the name, so it gets
/// "chromium:" + Helium's data folder (checked 12-01 with Helium 0.22.5.1 and yt-dlp 2026.10.21),
/// while the messages keep saying "Helium".</item>
/// </list>
/// </summary>
public class MusicVideoSignInHeliumAndWrapTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "noctis-mvhel-" + Guid.NewGuid().ToString("N")[..8]);

    public MusicVideoSignInHeliumAndWrapTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    // ── Helium ──

    [Fact]
    public void Helium_IsABrowserOfItsOwn()
    {
        Assert.Contains("helium", YtDlpParsing.CookieBrowsers(OSPlatform.Windows));
        Assert.Contains("helium", YtDlpParsing.CookieBrowsers(OSPlatform.OSX));
        Assert.Contains("helium", YtDlpParsing.CookieBrowsers(OSPlatform.Linux));
        Assert.Equal("firefox", YtDlpParsing.CookieBrowsers()[0]); // the default stays first
        Assert.Equal("helium", YtDlpParsing.NormalizeCookieBrowser(" Helium "));
        Assert.Equal("Helium", YtDlpParsing.CookieBrowserName("helium"));
        Assert.Equal("Helium", YtDlpParsing.CookieBrowserName(@"helium:D:\Profiles\Helium"));
    }

    [Fact]
    public void Helium_GoesToYtDlpAsChromiumAtItsDataFolder()
    {
        const string data = @"C:\Users\me\AppData\Local\imput\Helium\User Data";
        Assert.Equal("chromium:" + data, YtDlpParsing.YtDlpCookieSpec("helium", data));
        // A profile folder the user gave wins over Helium's own folder.
        Assert.Equal(@"chromium:D:\Profiles\Helium", YtDlpParsing.YtDlpCookieSpec(@"helium:D:\Profiles\Helium", data));
        // Every browser yt-dlp knows goes through as it is.
        Assert.Equal("firefox", YtDlpParsing.YtDlpCookieSpec("firefox", data));
        Assert.Equal(@"chromium:C:\p", YtDlpParsing.YtDlpCookieSpec(@"chromium:C:\p", data));

        var args = YtDlpParsing.WithCookiesFromBrowser(YtDlpParsing.StreamUrlArgs("https://www.youtube.com/watch?v=dQw4w9WgXcQ"), "Helium");
        var i = args.ToList().IndexOf("--cookies-from-browser");
        Assert.True(i >= 0);
        Assert.Equal("chromium:" + YtDlpParsing.HeliumDataFolder(), args[i + 1]);
        Assert.Equal("https://www.youtube.com/watch?v=dQw4w9WgXcQ", args[^1]);
    }

    [Fact]
    public void Helium_DataFolder_PerSystem()
    {
        Assert.Equal(Path.Combine(@"C:\Users\me\AppData\Local", "imput", "Helium", "User Data"),
            YtDlpParsing.HeliumDataFolder(OSPlatform.Windows, localAppData: @"C:\Users\me\AppData\Local"));
        Assert.Equal(Path.Combine("/Users/me", "Library", "Application Support", "net.imput.helium"),
            YtDlpParsing.HeliumDataFolder(OSPlatform.OSX, home: "/Users/me"));
        Assert.Equal(Path.Combine("/home/me", ".config", "net.imput.helium"),
            YtDlpParsing.HeliumDataFolder(OSPlatform.Linux, home: "/home/me", xdgConfigHome: ""));
        Assert.Equal(Path.Combine("/data/cfg", "net.imput.helium"),
            YtDlpParsing.HeliumDataFolder(OSPlatform.Linux, home: "/home/me", xdgConfigHome: "/data/cfg"));
    }

    /// <summary>yt-dlp's real lines from the 12-01 run against Helium 0.22.5.1 (running, then with
    /// a wrong folder): the message names Helium, not Chromium.</summary>
    [Theory]
    [InlineData("Extracting cookies from chromium\nERROR: Could not copy Chrome cookie database. See  https://github.com/yt-dlp/yt-dlp/issues/7271  for more info", "YtDlp.CookiesUnreadable")]
    [InlineData("ERROR: could not find chromium cookies database in \"C:\\Users\\me\\AppData\\Local\\imput\\Helium\\User Data\"", "YtDlp.CookiesNotFound")]
    public async Task Helium_FailuresSayHelium_AndTheRunGetsTheChromiumSpec(string stderr, string key)
    {
        IReadOnlyList<string>? seen = null;
        var tool = new YtDlpTool(new HttpClient(), _dir, () => string.Empty, () => "helium");
        Directory.CreateDirectory(tool.ToolsDirectory);
        File.WriteAllText(tool.InstalledPath, "fake");
        tool.JsRuntimes = (true, false);
        tool.LatestVersionFetcher = _ => Task.FromResult<string?>("2026.10.21");
        tool.Updater = _ => Task.CompletedTask;
        tool.Runner = (exe, args, onLine, ct) =>
        {
            if (args is ["--version"]) return Task.FromResult((0, "2026.10.21\n", string.Empty));
            seen = args;
            return Task.FromResult((1, string.Empty, stderr));
        };

        var ex = await Assert.ThrowsAsync<YtDlpAccessException>(() => tool.SearchAsync("q", 8, CancellationToken.None));

        Assert.Equal(Loc.T(key, "Helium"), ex.Message);
        Assert.NotNull(seen);
        var i = seen!.ToList().IndexOf("--cookies-from-browser");
        Assert.Equal("chromium:" + YtDlpParsing.HeliumDataFolder(), seen[i + 1]);
    }

    // ── The dialog shows a sign-in failure whole ──

    private sealed class NoSource : IYouTubeVideoSource
    {
        public bool IsAvailable => true;
        public Task<IReadOnlyList<YouTubeVideoInfo>> SearchAsync(string query, int count, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<YouTubeVideoInfo>>(Array.Empty<YouTubeVideoInfo>());
        public Task<YouTubeVideoInfo?> GetInfoAsync(string url, CancellationToken ct) => Task.FromResult<YouTubeVideoInfo?>(null);
        public Task<string> ResolveStreamUrlAsync(string videoId, int maxHeight, CancellationToken ct) => Task.FromResult(string.Empty);
    }

    [AvaloniaTheory]
    [InlineData("YtDlp.CookiesUnreadable")]
    [InlineData("YtDlp.CookiesEncrypted")]
    public void Dialog_ASignInFailure_IsShownWhole_NotCutAfterOneLine(string key)
    {
        var service = new MusicVideoStreamService(new NoSource(), new MusicVideoChoiceStore(Path.Combine(_dir, "choices.json")));
        var vm = new MusicVideoPickerViewModel(new Track
        {
            Id = Guid.NewGuid(),
            Title = "Never Gonna Give You Up",
            Artist = "Rick Astley",
            Duration = TimeSpan.FromSeconds(213),
            FilePath = @"C:\Music\Rick Astley\Never Gonna Give You Up.flac",
        }, service);
        var message = Loc.T(key, "Brave");
        vm.SearchStatus = message;
        vm.SaveStatus = message;

        var win = new MusicVideoPickerDialog { DataContext = vm }; // no search on open: the statuses stay
        win.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var card = win.FindControl<Grid>("CardContent")!;
            foreach (var name in new[] { "SearchStatusText", "SaveStatusText" })
            {
                var text = win.FindControl<TextBlock>(name)!;
                Assert.True(text.IsEffectivelyVisible, name);
                Assert.Equal(message, text.Text);
                var lines = text.TextLayout.TextLines;
                Assert.True(lines.Count > 1, $"{name}: one line of {lines.Count}, the message is cut");
                Assert.DoesNotContain(lines, l => l.HasCollapsed);
                // Every character is laid out (the layout adds an end-of-text marker of its own).
                Assert.True(lines.Sum(l => l.Length) >= message.Length, $"{name}: {lines.Sum(l => l.Length)} of {message.Length} characters");
                Assert.Equal(TextTrimming.None, text.TextTrimming);

                // And it stays inside the card.
                var topLeft = text.TranslatePoint(new Point(0, 0), card);
                Assert.NotNull(topLeft);
                Assert.True(topLeft!.Value.X >= 0 && topLeft.Value.X + text.Bounds.Width <= card.Bounds.Width + 0.5,
                    $"{name}: x {topLeft.Value.X:0.#} + {text.Bounds.Width:0.#} of {card.Bounds.Width:0.#}");
            }
        }
        finally { win.Close(); }
    }

    // ── The dialog's footer keeps every button, and Close, inside the card ──

    /// <summary>12-01, live: with a video chosen and saved, "Don't use a video for this song",
    /// "Remove saved video" and "Back to automatic" stood in one row: "Back to automatic" was cut
    /// by the card's edge and Close was outside it (the dialog closed with Escape only).</summary>
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void Dialog_Footer_EveryButtonStaysInsideTheCard(bool saved)
    {
        var store = new MusicVideoChoiceStore(Path.Combine(_dir, "choices.json"));
        var service = new MusicVideoStreamService(new NoSource(), store);
        var track = new Track
        {
            Id = Guid.NewGuid(),
            Title = "Never Gonna Give You Up",
            Artist = "Rick Astley",
            Duration = TimeSpan.FromSeconds(213),
            FilePath = Path.Combine(_dir, "Never Gonna Give You Up.flac"),
        };
        var kept = Path.Combine(_dir, "kept.mp4");
        File.WriteAllBytes(kept, new byte[16]);
        var saver = new MusicVideoSaver(service, store,
            (id, height, progress, ct) => Task.FromResult(kept),
            (t, file) => Task.FromResult<string?>(kept),
            (t, file) => { });
        service.SetUserVideo(track, new YouTubeVideoInfo("dQw4w9WgXcQ", "Rick Astley - Never Gonna Give You Up (Official Video)", "Rick Astley", 213));
        if (saved) saver.SaveAsync(track, 1080, null, CancellationToken.None).GetAwaiter().GetResult();
        var vm = new MusicVideoPickerViewModel(track, service, saver: saver);
        Assert.True(vm.HasUserChoice);
        Assert.Equal(saved, vm.IsVideoSaved);
        Assert.Equal(!saved, vm.CanSaveVideo);

        var win = new MusicVideoPickerDialog { DataContext = vm };
        win.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var card = win.FindControl<Grid>("CardContent")!;
            // 12-16: the song's choice is a switch (Automatic | Your pick | Off) beside the save pill.
            foreach (var name in new[] { "ModeAutomaticSeg", "ModeChosenSeg", "ModeOffSeg", saved ? "RemoveSavedButton" : "SaveVideoButton", "CloseButton" })
            {
                var button = win.FindControl<Control>(name)!;
                Assert.True(button.IsEffectivelyVisible, name);
                var at = button.TranslatePoint(new Point(0, 0), card);
                Assert.NotNull(at);
                Assert.True(at!.Value.X >= 0 && at.Value.X + button.Bounds.Width <= card.Bounds.Width + 0.5,
                    $"{name}: x {at.Value.X:0.#} + {button.Bounds.Width:0.#} is outside the card ({card.Bounds.Width:0.#} wide)");
                Assert.True(at.Value.Y >= 0 && at.Value.Y + button.Bounds.Height <= card.Bounds.Height + 0.5,
                    $"{name}: y {at.Value.Y:0.#} + {button.Bounds.Height:0.#} is outside the card ({card.Bounds.Height:0.#} tall)");
            }
        }
        finally { win.Close(); }
    }

    /// <summary>12-16 over 12-12's layout (owner: "the labels at the top are very confusing, like
    /// the No video button and also the buttons below that"): the title left and the X alone right
    /// in the header (in the accent, no Close at the bottom); what the song plays as one labelled
    /// choice, Automatic | Your pick | Off, with "Save to computer" beside it; the Search results |
    /// Paste a link switch right above the pages; "Playing now" on the video that plays. Still no
    /// song line and no "Your choice: …" (owner 12-09).</summary>
    [AvaloniaFact]
    public void Dialog_XAloneInTheHeader_TheSongsChoiceIsOneLabelledSwitch_PagesBelow()
    {
        var store = new MusicVideoChoiceStore(Path.Combine(_dir, "choices.json"));
        var service = new MusicVideoStreamService(new NoSource(), store);
        var track = new Track
        {
            Id = Guid.NewGuid(),
            Title = "Never Gonna Give You Up",
            Artist = "Rick Astley",
            Duration = TimeSpan.FromSeconds(213),
            FilePath = Path.Combine(_dir, "Never Gonna Give You Up.flac"),
        };
        var picked = new YouTubeVideoInfo("dQw4w9WgXcQ", "Rick Astley - Never Gonna Give You Up (Official Video)", "Rick Astley", 213);
        service.SetUserVideo(track, picked);
        var vm = new MusicVideoPickerViewModel(track, service);
        vm.Results.Add(new MusicVideoCandidateRow(picked));
        vm.Results.Add(new MusicVideoCandidateRow(new YouTubeVideoInfo("LM8dsLtUs2A", "Rick Astley - Never Gonna Give You Up (Lyrics)", "Lyrics", 213)));
        foreach (var row in vm.Results) row.IsCurrent = row.Info.Id == picked.Id;
        var win = new MusicVideoPickerDialog { DataContext = vm };
        win.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var card = win.FindControl<Grid>("CardContent")!;
            var texts = card.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).ToList();
            Assert.DoesNotContain(texts, t => (t.Text ?? t.Inlines?.Text ?? string.Empty) == "Rick Astley");

            // Header: title at the left edge, the X alone on its row at the right, in the accent.
            var title = win.FindControl<TextBlock>("TitleText")!;
            var close = win.FindControl<Button>("CloseButton")!;
            var titleAt = title.TranslatePoint(default, card)!.Value;
            var closeAt = close.TranslatePoint(default, card)!.Value;
            Assert.InRange(titleAt.X, 20, 36);
            Assert.True(closeAt.X + close.Bounds.Width > card.Bounds.Width - 40, $"X at {closeAt.X:0.#}");
            Assert.True(Math.Abs(titleAt.Y + title.Bounds.Height / 2 - (closeAt.Y + close.Bounds.Height / 2)) < 4);
            Assert.Contains("pill-round", close.Classes);
            Assert.Contains("pill-primary", close.Classes);
            Assert.Single(win.FindControl<StackPanel>("HeaderActions")!.Children, c => c.IsVisible);
RoundGlyphCentring1212Tests.AssertRoundButtonsHaveHoverRoom(win); // owner 12-12: hovered, the circles keep their sides
            Assert.Single(card.GetVisualDescendants().OfType<Button>(), b => b.IsEffectivelyVisible && b.Command == vm.CloseCommand);

            // The song's choice: a labelled switch, its three states written out, under the header.
            var label = win.FindControl<TextBlock>("ModeLabel")!;
            Assert.Equal(Loc.T("MusicVideo.ModeLabel"), label.Text);
            var auto = win.FindControl<RadioButton>("ModeAutomaticSeg")!;
            var chosen = win.FindControl<RadioButton>("ModeChosenSeg")!;
            var off = win.FindControl<RadioButton>("ModeOffSeg")!;
            Assert.Equal(Loc.T("MusicVideo.ModeAutomatic"), auto.Content);
            Assert.Equal(Loc.T("MusicVideo.ModeChosen"), chosen.Content);
            Assert.Equal(Loc.T("MusicVideo.ModeOff"), off.Content);
            Assert.True(chosen.IsEffectivelyVisible && chosen.IsChecked == true);
            Assert.False(auto.IsChecked == true || off.IsChecked == true);
            // Owner 12-18: the artist page's switch, its white pill on the pick from the first show.
            SegmentedPill.AssertSharedLook(chosen);
            Assert.True(SegmentedPill.PumpUntil(() => SegmentedPill.RestsOn(chosen)));
            Assert.True(label.TranslatePoint(default, card)!.Value.Y > closeAt.Y + close.Bounds.Height);
            Assert.Equal(Loc.T("MusicVideo.ModeAutomaticTip", Loc.T("Settings.MusicVideoAutoFind")), ToolTip.GetTip(auto));
            foreach (var seg in new[] { auto, chosen, off }) Assert.NotNull(ToolTip.GetTip(seg));

            // "Save to computer", with its name written on it, beside the switch.
            var actions = win.FindControl<WrapPanel>("SongActions")!;
            var save = win.FindControl<Button>("SaveVideoButton")!;
            Assert.Same(actions, save.Parent);
            Assert.Null(win.FindControl<Button>("NoVideoButton"));
            Assert.Null(win.FindControl<Button>("AutomaticButton"));

            // The playing video is marked "Playing now" and has no Use button; the others have one.
            var rows = card.GetVisualDescendants().OfType<Border>().Where(b => b.Name == "PlayingNowBadge").ToList();
            Assert.Single(rows, b => b.IsEffectivelyVisible);
            Assert.Contains(card.GetVisualDescendants().OfType<TextBlock>(), t => t.IsEffectivelyVisible && t.Text == Loc.T("MusicVideo.Current"));
            var useButtons = card.GetVisualDescendants().OfType<Button>().Where(b => b.Command == vm.UseCandidateCommand).ToList();
            Assert.Equal(1, useButtons.Count(b => b.IsEffectivelyVisible));

            // Search results first; Paste a link shows the link box instead of the list. The page
            // switch sits under the song's choice, right above the pages.
            var link = win.FindControl<TextBox>("LinkBox")!;
            var seg2 = win.FindControl<RadioButton>("ResultsPageSeg")!;
            Assert.True(vm.IsResultsPage);
            Assert.False(link.IsEffectivelyVisible);
            Assert.True(seg2.TranslatePoint(default, card)!.Value.Y > off.TranslatePoint(default, card)!.Value.Y + off.Bounds.Height);
            var linkSeg = win.FindControl<RadioButton>("LinkPageSeg")!;
            SegmentedPill.AssertSharedLook(linkSeg);
            Assert.True(SegmentedPill.RestsOn(seg2));
            SegmentedPill.AssertSlides(seg2, linkSeg, () => linkSeg.IsChecked = true);
            Assert.True(vm.IsLinkPage);
            Assert.True(link.IsEffectivelyVisible);
            Assert.True(seg2.TranslatePoint(default, card)!.Value.Y < link.TranslatePoint(default, card)!.Value.Y);

            // Off: no video for the song, at once; the dialog stays on the new state.
            var closed = false;
            vm.Closed += (_, _) => closed = true;
            off.IsChecked = true;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(MusicVideoChoiceKind.NoVideo, service.GetChoice(track)?.Kind);
            Assert.True(vm.IsOffMode);
            Assert.False(chosen.IsEffectivelyVisible); // no pick of the user's left to go back to
            Assert.False(closed);
            Assert.DoesNotContain(vm.Results, r => r.IsCurrent);

            // Automatic: the user's choice is forgotten.
            auto.IsChecked = true;
            Dispatcher.UIThread.RunJobs();
            Assert.Null(service.GetChoice(track));
            Assert.True(vm.IsAutomaticMode && !vm.IsOffMode && !vm.IsChosenMode);

            // The commands the menus use still work as before ("No video" toggles).
            vm.NoVideoCommand.Execute(null);
            Assert.Equal(MusicVideoChoiceKind.NoVideo, service.GetChoice(track)?.Kind);
            var again = new MusicVideoPickerViewModel(track, service);
            Assert.True(again.IsOffMode);
            again.NoVideoCommand.Execute(null);
            Assert.Null(service.GetChoice(track));
        }
        finally { win.Close(); }
    }
}

using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Threading;
using Noctis.Localization;
using Noctis.Mobile.Services;
using Noctis.Mobile.Services.Scrobbling;
using Noctis.Mobile.ViewModels;
using Noctis.Mobile.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Eyeball probe for Settings › Scrobbling (GitHub #291, Scrobble After): the page in both routes
/// and the choices sheet, on a narrow phone (360 dp), in English, German and Persian (right to
/// left). Runs only with NOCTIS_TEST_SKIA=1 and NOCTIS_SCROBBLING_SHOTS=&lt;dir&gt;. No network:
/// every request the scrobbler could make is answered 404 here.
/// </summary>
public class MobileScrobblingShotsTests
{
    private sealed class NoNetwork : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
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
        Motion.FinishAll();
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public async Task Shots_ScrobblingPage_BothRoutes_EnglishGermanPersian()
    {
        var dir = Environment.GetEnvironmentVariable("NOCTIS_SCROBBLING_SHOTS");
        if (!HeadlessTestApp.RealRendering || string.IsNullOrEmpty(dir)) return;
        Directory.CreateDirectory(dir);
        var app = Application.Current!;
        app.Resources["InterSemiBold"] = FontFamily.Default;
        try { FontManager.Current.AddFontCollection(new Avalonia.Fonts.Inter.InterFontCollection()); }
        catch (ArgumentException) { }
        app.Resources.MergedDictionaries.Add(new ResourceInclude(new Uri("avares://Noctis.Mobile/")) { Source = new Uri("avares://Noctis.UI/Assets/Icons.axaml") });
        app.Styles.Add(new StyleInclude(new Uri("avares://Noctis.Mobile/")) { Source = new Uri("avares://Noctis.UI/Assets/Styles.axaml") });
        new MobileTheme().Apply(app, "Ink", MobileTheme.DefaultAccent);

        using var rig = MobileFixtures.MakeRig(seed: p => p.UpdateSettingsAsync(s => s.ScrobbleThresholdPercent = 75));
        var scrobbler = new PhoneScrobbler(rig.Persistence, new HttpClient(new NoNetwork())) { AutoFlush = false };
        await Task.Run(scrobbler.LoadAsync);
        var shell = new ShellViewModel(rig.Shell.Library, rig.Shell.Player, rig.Shell.Lyrics)
        {
            Scrobbler = scrobbler,
            Marshal = a => a(),
            TintFactory = rig.Shell.TintFactory,
        };
        var window = MobileFixtures.Mount(shell, out _, 360, 1000);
        try
        {
            foreach (var culture in new[] { "en", "de", "fa" })
            {
                Loc.Instance.SetCulture(culture);
                shell.Relabel();
                shell.OpenSettingsCommand.Execute(null);
                var settings = (SettingsPageViewModel)shell.CurrentPage!;
                await settings.Loaded;
                settings.Pane = SettingsPane.Scrobbling;
                foreach (var fromPhone in new[] { false, true })
                {
                    await scrobbler.SetFromPhoneAsync(fromPhone);
                    Pump(600);
                    window.CaptureRenderedFrame()!.Save(Path.Combine(dir, $"Scrobbling {(fromPhone ? "From This Phone" : "Through Computer")} {culture}.png"));
                }
                settings.Scrobbling.ChooseScrobbleAfterCommand.Execute(null);
                Pump(600);
                window.CaptureRenderedFrame()!.Save(Path.Combine(dir, $"Scrobble After sheet {culture}.png"));
                shell.ClosePrompt(shell.Prompt!);
                for (var i = 0; i < 4 && shell.CurrentPage is SettingsPageViewModel; i++) shell.TryHandleBack();
                Pump(300);
            }
        }
        finally
        {
            Loc.Instance.SetCulture("en");
            window.Close();
        }
    }
}

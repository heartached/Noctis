using System.Diagnostics;
using System.Reflection;
using System.Text;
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
/// Measurement, not a check: NOCTIS_DISK_TRACE=&lt;file&gt; appends how long each step of
/// opening an album page (and playing its song) holds the UI thread when the music sits on a
/// path that never answers (\\192.0.2.1, a documentation address: every file call on it waits
/// for the network timeout, as a sleeping drive waits to spin up). The app's own data (covers,
/// loops) stays on the local test profile.
/// </summary>
public class AlbumPageDiskTrace1216Tests
{
    private const string Unreachable = @"\\192.0.2.1\music";

    [AvaloniaFact]
    public async Task Trace_AlbumPageOpen_OnAnUnreachableMusicPath()
    {
        var outFile = Environment.GetEnvironmentVariable("NOCTIS_DISK_TRACE");
        if (string.IsNullOrEmpty(outFile)) Assert.Skip("measurement: set NOCTIS_DISK_TRACE=<file>");
        var sb = new StringBuilder("--- album page on an unreachable music path\n");
        // Windows remembers an unreachable host for a while, so each step gets a host of its own.
        var host = 0;
        Album? pointed = null;
        void Step(string name, Action a)
        {
            host++;
            if (pointed != null)
                foreach (var t in pointed.Tracks)
                    t.FilePath = Path.Combine($@"\\192.0.2.{host}\music", Path.GetFileName(Path.GetDirectoryName(t.FilePath)!), Path.GetFileName(t.FilePath));
            var sw = Stopwatch.StartNew();
            a();
            sb.AppendLine($"  {name}: {sw.Elapsed.TotalMilliseconds:F0} ms");
        }
        try
        {
            AddToPlaylistDialogTests.EnsureAppStyles();
            var (lib, _, album) = AlbumMenuOpen1216Tests.BigLibrary(Unreachable);
            var persistence = new TestPersistenceService();
            var covers = new AnimatedCoverService(persistence);
            var first = album.Tracks[0];
            pointed = album;

            Step("AnimatedCoverService.Resolve(first song) alone", () => covers.Resolve(first));
            Step("header cover File.Exists (app data)", () => File.Exists(persistence.GetArtworkPath(album.Id)));

            var player = new PlayerViewModel(new FakeAudioPlayer(), lib, persistence, covers);
            AlbumDetailViewModel vm = null!;
            Step("album page view model (constructor)", () =>
                vm = new AlbumDetailViewModel(album, player, persistence, lib, new SidebarViewModel(persistence, lib), null!));

            Window win = null!;
            Step("album page view shown + its posted work", () =>
            {
                win = new Window { Width = 1400, Height = 900, Content = new AlbumDetailView { DataContext = vm } };
                win.Show();
                Dispatcher.UIThread.RunJobs();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                Dispatcher.UIThread.RunJobs();
            });
            await Task.Delay(50);
            Step("posted work after 50 ms", () => Dispatcher.UIThread.RunJobs());

            Step("library refresh (RefreshFromLibrary)", () =>
            {
                lib.RaiseLibraryUpdated();
                Dispatcher.UIThread.RunJobs();
            });

            // Back from history with a loop beside the music (cover.mp4 on the drive).
            vm.IsActive = false;
            Step("back to the page (ResolveAnimatedCoverIfGone)", () =>
            {
                vm.AnimatedCoverPath = Path.Combine(Path.GetDirectoryName(first.FilePath)!, "cover.mp4");
                vm.IsActive = true;
                Dispatcher.UIThread.RunJobs();
            });

            var load = typeof(PlayerViewModel).GetMethod("LoadAlbumArt", BindingFlags.NonPublic | BindingFlags.Instance)!;
            Step("player: a song of it starts (LoadAlbumArt)", () => load.Invoke(player, new object[] { first }));
            Step("player: RefreshAnimatedCover", () => player.RefreshAnimatedCover());
            win.Close();
        }
        finally
        {
            File.AppendAllText(outFile!, sb.ToString());
        }
    }
}

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Noctis.Helpers;
using Noctis.Models;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-05 (Discord, Mapletic "Add Checkbox" / Luwi): pictures of the playlist page in checkbox
/// mode (three rows ticked, the cursor on a fourth, the floating bar with its key hints) and of a
/// plain selection, dark and Light, at Interface Size 100 % and 200 %. Real rendering only:
/// NOCTIS_TEST_SKIA=1 and NOCTIS_SELECT_SHOTS_DIR set.
/// </summary>
public class Selection1205ShotsTests
{
    private readonly ITestOutputHelper _o;
    public Selection1205ShotsTests(ITestOutputHelper o) => _o = o;

    [AvaloniaFact]
    public void CheckboxMode_SavePngs()
    {
        var dir = Environment.GetEnvironmentVariable("NOCTIS_SELECT_SHOTS_DIR");
        if (!HeadlessTestApp.RealRendering || string.IsNullOrEmpty(dir)) return;
        Directory.CreateDirectory(dir);
        ArtistOverviewShotsTests.EnsureAppStyles();
        using var shots = new PlaylistPageShotsTests(_o);

        foreach (var (name, kind, scale, light, check) in new[]
                 {
                     ("check-short-dark", "short", 1.0, false, true),
                     ("check-short-light", "short", 1.0, true, true),
                     ("check-runs-dark", "runs", 1.0, false, true),
                     ("check-short-dark-ui200", "short", 2.0, false, true),
                     ("plain-short-dark", "short", 1.0, false, false),
                     ("plain-short-light", "short", 1.0, true, false),
                 })
        {
            UiScale.SetFactor(scale);
            var (view, win, vm) = shots.Mount(new PlaylistPageShotsTests.Scene(name, kind, Height: scale > 1 ? 1300 : 1000, Scale: scale));
            try
            {
                if (light) win.RequestedThemeVariant = ThemeVariant.Light;
                var songs = vm.Tracks.ToList();
                var mode = (TrackCheckMode)typeof(PlaylistView).GetField("_checkMode", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(view)!;
                var selected = (HashSet<Track>)typeof(PlaylistView).GetField("_selectedTracks", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(view)!;
                if (check)
                {
                    mode.Start(songs[1]);
                    mode.Toggle(songs[3]);
                    mode.Toggle(songs[4]);
                    mode.Clicked(songs[2]);
                }
                else
                {
                    // A plain click on row 2 (selected) while row 0 plays.
                    selected.Add(songs[2]);
                    selected.Add(songs[5]);
                    mode.Repaint();
                    vm.SelectedCount = 3;
                    vm.CurrentPlayingTrackId = songs[0].Id;
                    songs[0].IsNowPlaying = true;
                    selected.Add(songs[0]); // selected and playing: both must read
                    mode.Repaint();
                }
                ArtistOverviewShotsTests.Pump(300);
                var path = Path.Combine(dir, $"{name}.png");
                win.CaptureRenderedFrame()!.Save(path);
                _o.WriteLine(path);
            }
            finally
            {
                win.Close();
                UiScale.SetFactor(1.0);
            }
        }
    }
}

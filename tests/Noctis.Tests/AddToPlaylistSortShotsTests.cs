using System.Collections.ObjectModel;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Styling;
using Noctis.Helpers;
using Noctis.Models;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// GitHub #285: pictures of the Add to Playlist dialog with its Sort button beside "Your
/// Playlists" (the issue's playlists, two ticked), Default and Name, dark and Light, at
/// Interface Size 100 % and 200 %. Real rendering only: NOCTIS_TEST_SKIA=1 and
/// NOCTIS_PLSORT_SHOTS_DIR set.
/// </summary>
public class AddToPlaylistSortShotsTests
{
    private readonly ITestOutputHelper _o;
    public AddToPlaylistSortShotsTests(ITestOutputHelper o) => _o = o;

    private static ObservableCollection<PlaylistNavItem> IssueLists()
    {
        var list = new ObservableCollection<PlaylistNavItem>();
        foreach (var (name, color, tracks) in new[]
                 {
                     ("Ambient", "#85C1E2", 0), ("Warehouse", "#95A5A6", 1), ("Techno, Hard", "#F4A261", 0),
                     ("Techno, Dub", "#8E44AD", 0), ("Opener", "#BB8FCE", 0), ("Mix 10", "#52B788", 12), ("Mix 2", "#E07A5F", 7),
                 })
            list.Add(new PlaylistNavItem
            {
                Key = $"playlist:{name}", Label = name, PlaylistId = Guid.NewGuid(), Color = color, TrackCount = tracks,
                MetaText = $"{tracks} {(tracks == 1 ? "track" : "tracks")} · {tracks * 4} min",
            });
        return list;
    }

    [AvaloniaFact]
    public void SortButton_SavePngs()
    {
        var dir = Environment.GetEnvironmentVariable("NOCTIS_PLSORT_SHOTS_DIR");
        if (!HeadlessTestApp.RealRendering || string.IsNullOrEmpty(dir)) return;
        Directory.CreateDirectory(dir);
        ArtistOverviewShotsTests.EnsureAppStyles();
        AddToPlaylistDialogTests.EnsureAppStyles();
        UiScale.Install();

        foreach (var (name, mode, scale, light) in new[]
                 {
                     ("atp-default-dark", "default", 1.0, false),
                     ("atp-name-dark", "name", 1.0, false),
                     ("atp-name-light", "name", 1.0, true),
                     ("atp-name-dark-ui200", "name", 2.0, false),
                     ("atp-name-light-ui200", "name", 2.0, true),
                 })
        {
            UiScale.SetFactor(scale);
            var vm = new AddToPlaylistDialogViewModel(IssueLists(), 1, sortMode: mode);
            vm.ToggleRowCommand.Execute(vm.Rows.First(r => r.Playlist.Label == "Warehouse"));
            vm.ToggleRowCommand.Execute(vm.Rows.First(r => r.Playlist.Label == "Mix 2"));
            var win = new AddToPlaylistDialog
            {
                DataContext = vm,
                RequestedThemeVariant = light ? ThemeVariant.Light : ThemeVariant.Dark,
                Width = 620 * scale, Height = 760 * scale,
            };
            try
            {
                win.Show();
                ArtistOverviewShotsTests.Pump(700);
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

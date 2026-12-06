using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Localization;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-01: the playlist page's floating selection bar read "3 selected" in every language (a
/// StringFormat in the XAML), and its "Added" column wrote the date with the computer's month
/// names, not the app language's ("Nov 30" in a German app).
/// </summary>
[Collection("UI language switch")]
public class PlaylistSelectionBarLanguageTests
{
    [AvaloniaFact]
    public async Task SelectionBar_Count_IsInTheAppLanguage()
    {
        var (win, view, _, _) = await PlaylistScrollLayoutCycleTests.Mount(PlaylistScrollLayoutCycleTests.AlbumRunTracks(5));
        try
        {
            Loc.Instance.SetCulture("de");
            var vm = (Noctis.ViewModels.PlaylistViewModel)view.DataContext!;
            vm.SelectedCount = 3;
            Dispatcher.UIThread.RunJobs();
            var bar = view.FindControl<Control>("SelectionBar")!; // the shared TrackSelectionBar (12-05)
            var text = bar.GetVisualDescendants().OfType<TextBlock>().First().Text;
            Assert.Equal("3 ausgewählt", text);
        }
        finally
        {
            Loc.Instance.SetCulture("en");
            win.Close();
        }
    }

    [AvaloniaFact]
    public void AddedColumn_Date_IsInTheAppLanguage()
    {
        var converter = new Noctis.Converters.PlaylistAddedConverter();
        var march = new DateTime(DateTime.Now.Year, 3, 18, 12, 0, 0, DateTimeKind.Local);
        try
        {
            Loc.Instance.SetCulture("de");
            var text = (string)converter.Convert(new object?[] { Guid.NewGuid(), march }, typeof(string), "display",
                System.Globalization.CultureInfo.GetCultureInfo("en-US"))!;
            Assert.Equal("18. März", text);
        }
        finally
        {
            Loc.Instance.SetCulture("en");
        }
    }
}

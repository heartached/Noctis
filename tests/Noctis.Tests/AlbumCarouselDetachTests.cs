using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Noctis.Controls;
using Noctis.Models;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-01 perf: the carousel watched its album list for as long as it lived, so the list's owner
/// (an artist page's view model, kept for Back) held the carousel and the whole artist page view
/// around it after the page was left. Off screen it no longer watches; back on screen it catches
/// up with what changed meanwhile.
/// </summary>
public class AlbumCarouselDetachTests
{
    private static Album Alb(string name) => new() { Id = Guid.NewGuid(), Name = name, Artist = "A", Year = 2000 };

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference ShowThenLeave(ObservableCollection<Album> albums)
    {
        var carousel = new AlbumCarousel { Albums = albums };
        var window = new Window { Width = 1200, Height = 560, Content = carousel };
        window.Show();
        window.UpdateLayout();
        window.Content = null;
        window.Close();
        Dispatcher.UIThread.RunJobs();
        return new WeakReference(carousel);
    }

    [AvaloniaFact]
    public void LeftCarousel_IsNotHeldByItsAlbumList()
    {
        var albums = new ObservableCollection<Album>(Enumerable.Range(0, 8).Select(i => Alb($"Album {i}")));
        var weak = ShowThenLeave(albums);
        for (var i = 0; i < 3 && weak.IsAlive; i++)
        {
            Dispatcher.UIThread.RunJobs();
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        Assert.False(weak.IsAlive, "the album list still holds the carousel it was shown in");
        GC.KeepAlive(albums);
    }

    [AvaloniaFact]
    public void BackOnScreen_ShowsWhatChangedWhileAway_AndWatchesAgain()
    {
        var albums = new ObservableCollection<Album>(Enumerable.Range(0, 8).Select(i => Alb($"Album {i}")));
        var carousel = new AlbumCarousel { Albums = albums };
        var window = new Window { Width = 1200, Height = 560, Content = carousel };
        window.Show();
        window.UpdateLayout();

        window.Content = null;
        var whileAway = Alb("Added while away");
        albums.Insert(0, whileAway);
        window.Content = carousel;
        window.UpdateLayout();
        Assert.Contains(carousel.RealizedCards.Values, c => ReferenceEquals(c.Album, whileAway));

        var afterwards = Alb("Added after");
        albums.Insert(0, afterwards);
        window.UpdateLayout();
        Assert.Contains(carousel.RealizedCards.Values, c => ReferenceEquals(c.Album, afterwards));
        window.Close();
    }
}

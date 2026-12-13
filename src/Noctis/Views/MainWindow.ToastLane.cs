using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.ViewModels;

namespace Noctis.Views;

/// <summary>
/// The "Playing Next" pill (QueueToastHost, 80 px off the bottom) and a song list's selection bar
/// (TrackSelectionBar, 84 px) share the lane above the player island: choosing Play Next from the
/// bar put the pill over the bar for its 2 s (12-13). While the page's bar is up the pill rides
/// above it instead, a small gap clear of the bar's top.
/// </summary>
public partial class MainWindow
{
    /// <summary>Space between the bar's top edge and the pill's bottom edge.</summary>
    internal const double ToastAboveBarGap = 8;

    private Control? _queueToastHost;
    private bool _toastLanePosted;

    private void InitializeToastLane(MainWindowViewModel vm)
    {
        _queueToastHost = this.FindControl<Control>("QueueToastHost");
        if (_queueToastHost == null) return;
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainWindowViewModel.IsSelectionBarUp)) QueueToastLane();
        };
        vm.QueueToast.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(QueueToastViewModel.IsShown)) UpdateToastLane();
        };
        UpdateToastLane();
    }

    /// <summary>After the bar's own layout pass, so its height is known.</summary>
    private void QueueToastLane()
    {
        if (_toastLanePosted) return;
        _toastLanePosted = true;
        Dispatcher.UIThread.Post(() =>
        {
            _toastLanePosted = false;
            UpdateToastLane();
        }, DispatcherPriority.Loaded);
    }

    internal void UpdateToastLane()
    {
        if (_queueToastHost == null || DataContext is not MainWindowViewModel vm) return;
        double lift = 0;
        if (vm.IsSelectionBarUp
            && _pageHost?.GetVisualDescendants().OfType<TrackSelectionBar>().FirstOrDefault(b => b.IsEffectivelyVisible) is { } bar
            && bar.Bounds.Height > 0
            && bar.TranslatePoint(default, this) is { } barTop
            && _queueToastHost.GetVisualParent() is Visual hostParent
            && hostParent.TranslatePoint(new Point(0, _queueToastHost.Bounds.Bottom), this) is { } pillBottom)
        {
            // The bar lives in the page (its 84 px are from the page's bottom), the pill in the
            // window overlay: compare them where they are drawn.
            lift = Math.Max(0, pillBottom.Y - (barTop.Y - ToastAboveBarGap));
        }
        if (_queueToastHost.RenderTransform is TranslateTransform t && t.Y == -lift) return;
        _queueToastHost.RenderTransform = lift > 0 ? new TranslateTransform(0, -lift) : null;
    }
}

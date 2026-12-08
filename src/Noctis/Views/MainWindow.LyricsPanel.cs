using System;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Noctis.Models;
using Noctis.ViewModels;

namespace Noctis.Views;

/// <summary>
/// The lyrics side panel's place in the window (Discord 12-08): open / shut, its width and the
/// drag of its left edge, the room the page and the islands leave it while "Keep the Lyrics Panel
/// Open" docks it, and the plain background. The rules (what opens, closes or hides it) live in
/// <see cref="MainWindowViewModel"/>; this lays them out.
/// </summary>
public partial class MainWindow
{
    private LyricsPanelResizeGrip? _lyricsPanelGrip;
    private Grid? _lyricsPanelBody;
    private ContentControl? _pageHost;
    /// <summary>The islands and pills centred over the window's bottom, with their XAML margins: a
    /// docked panel's room is added on their right so they centre beside it.</summary>
    private (Control Control, Thickness Margin)[] _bottomCentred = Array.Empty<(Control, Thickness)>();
    /// <summary>What the panel's wrapper was last told: null before the first time.</summary>
    private bool? _lyricsPanelShownApplied;

    /// <summary>Wires the panel's layout to the view model. Called once the settings are loaded.</summary>
    private void InitializeLyricsPanelLayout(MainWindowViewModel vm)
    {
        _lyricsPanelBody = this.FindControl<Grid>("LyricsPanelBody");
        _pageHost = this.FindControl<ContentControl>("PageHost");
        var bottom = new System.Collections.Generic.List<(Control, Thickness)>();
        foreach (var name in new[] { "PlaybackIsland", "IdleIsland", "QueueToastHost", "HandoffPromptHost" })
            if (this.FindControl<Control>(name) is { } c) bottom.Add((c, c.Margin));
        _bottomCentred = bottom.ToArray();

        if (this.FindControl<Border>("LyricsPanelResizeGrip") is { } grip)
            _lyricsPanelGrip = new LyricsPanelResizeGrip(grip,
                () => vm.LyricsPanelWidth,
                () => LyricsPanelMetrics.MaxForHost(vm.LyricsPanelHostWidth),
                width => vm.LyricsPanelWidth = width,
                vm.CommitLyricsPanelWidth);

        if (_contentDockPanel != null)
        {
            _contentDockPanel.SizeChanged += (_, e) => vm.LyricsPanelHostWidth = e.NewSize.Width;
            vm.LyricsPanelHostWidth = _contentDockPanel.Bounds.Width;
        }
        vm.Settings.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SettingsViewModel.LyricsPanelPlainBackground))
                GetLyricsPanelView()?.SetPlainBackground(vm.Settings.LyricsPanelPlainBackground);
        };
        ApplyLyricsPanelLayout(vm);
        ApplyLyricsPanelShown(vm);
    }

    /// <summary>The view model's panel properties changed (see <see cref="MainWindowViewModel.IsLyricsPanelShown"/>).</summary>
    private void OnLyricsPanelPropertyChanged(MainWindowViewModel vm, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(MainWindowViewModel.IsLyricsPanelShown):
                ApplyLyricsPanelShown(vm);
                break;
            case nameof(MainWindowViewModel.LyricsPanelPageInset):
            case nameof(MainWindowViewModel.LyricsPanelWidth):
                ApplyLyricsPanelLayout(vm);
                break;
        }
    }

    /// <summary>Slides the panel open or shut. Shut, its subtree leaves layout and render once the
    /// slide is over (a hidden-but-visible panel re-laid-out its word cells on every lyrics load,
    /// the track-start UI stall) and the view leaves the visible-surface tally.</summary>
    private void ApplyLyricsPanelShown(MainWindowViewModel vm)
    {
        if (_lyricsPanelWrapper == null) return;
        var shown = vm.IsLyricsPanelShown;
        if (_lyricsPanelShownApplied == shown) return;
        _lyricsPanelShownApplied = shown;
        if (shown)
        {
            EnsureLyricsPanelLoaded(vm);
            _lyricsPanelWrapper.IsVisible = true;
            _lyricsPanelWrapper.Width = LyricsPanelMetrics.Clamp(vm.LyricsPanelWidth) + 16;
            GetLyricsPanelView()?.SetShown(true);
            return;
        }
        _lyricsPanelWrapper.Width = 0;
        Avalonia.Threading.DispatcherTimer.RunOnce(() =>
        {
            if (_lyricsPanelWrapper != null &&
                DataContext is MainWindowViewModel m && !m.IsLyricsPanelShown)
            {
                _lyricsPanelWrapper.IsVisible = false;
                // Hiding does not detach the view, so un-register it
                // as a lyrics surface explicitly (parks the sync
                // timer, word clock and flowing backdrop).
                GetLyricsPanelView()?.SetShown(false);
            }
        }, TimeSpan.FromMilliseconds(240));
    }

    /// <summary>The panel's width, and the room the page and the bottom islands leave it.</summary>
    private void ApplyLyricsPanelLayout(MainWindowViewModel vm)
    {
        var width = LyricsPanelMetrics.Clamp(vm.LyricsPanelWidth);
        if (_lyricsPanelBody != null) _lyricsPanelBody.Width = width;
        if (_lyricsPanelWrapper is { } wrapper && vm.IsLyricsPanelShown)
        {
            // Mid-drag the edge follows the pointer: no 200 ms width ease behind it.
            var transitions = wrapper.Transitions;
            if (_lyricsPanelGrip?.IsDragging == true) wrapper.Transitions = null;
            wrapper.Width = width + 16;
            wrapper.Transitions = transitions;
        }

        var inset = vm.LyricsPanelPageInset;
        if (_pageHost != null) _pageHost.Margin = new Thickness(0, 0, inset, 0);
        foreach (var (control, margin) in _bottomCentred)
            control.Margin = new Thickness(margin.Left, margin.Top, margin.Right + inset, margin.Bottom);
    }
}

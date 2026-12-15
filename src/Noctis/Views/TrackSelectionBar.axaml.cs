using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Noctis.Helpers;
using Noctis.ViewModels;

namespace Noctis.Views;

/// <summary>
/// The floating selection bar of a song list. DataContext: the page's
/// <see cref="TrackSelectionState"/>. Each button raises an event the page handles with its
/// selection (the page owns the selection; this only shows it).
/// </summary>
public partial class TrackSelectionBar : UserControl
{
    public event EventHandler? AddToPlaylistRequested;
    public event EventHandler? PlayNextRequested;
    public event EventHandler? FavoriteRequested;
    public event EventHandler? RemoveRequested;
    /// <summary>Done (checkbox mode) or the clear button: end the mode, clear the selection.</summary>
    public event EventHandler? DoneRequested;

    public TrackSelectionBar()
    {
        InitializeComponent();
        AddToPlaylistButton.Click += (_, e) => Raise(AddToPlaylistRequested, e);
        PlayNextButton.Click += (_, e) => Raise(PlayNextRequested, e);
        FavoriteButton.Click += (_, e) => Raise(FavoriteRequested, e);
        RemoveButton.Click += (_, e) => Raise(RemoveRequested, e);
        DoneButton.Click += (_, e) => Raise(DoneRequested, e);
        ClearButton.Click += (_, e) => Raise(DoneRequested, e);

        var mac = PlatformHelper.IsMacOS;
        SpaceCap.Text = ShortcutKeyFormatter.KeyName(Key.Space, mac);
        EnterCap.Text = ShortcutKeyFormatter.KeyName(Key.Return, mac);
    }

    private void Raise(EventHandler? handler, RoutedEventArgs e)
    {
        e.Handled = true;
        handler?.Invoke(this, EventArgs.Empty);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Localization.Loc.Instance.CultureChanged += OnCultureChanged;
        (DataContext as TrackSelectionState)?.Relabel();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Localization.Loc.Instance.CultureChanged -= OnCultureChanged;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnCultureChanged(object? sender, EventArgs e) => (DataContext as TrackSelectionState)?.Relabel();
}

using System;
using System.ComponentModel;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Noctis.ViewModels;

namespace Noctis.Views;

/// <summary>Sidebar Lyrics Studio page; the surface itself is <see cref="LyricsStudioPanel"/>.</summary>
public partial class LyricsStudioView : UserControl
{
    public LyricsStudioView()
    {
        InitializeComponent();
    }

    /// <summary>Settings › Lyrics › Lyrics background: the background video and the music video
    /// switches that this page used to fold out live there now (Discord 11-29).</summary>
    private void OnLyricsBackgroundSettingsClick(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this)?.DataContext is MainWindowViewModel main) main.OpenLyricsBackgroundSettings();
    }

    /// <summary>The empty page's two cards stack when narrow (the Studio's own body rule).</summary>
    private void OnEmptyColumnsSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (sender is Grid grid) grid.Classes.Set("narrow", e.NewSize.Width <= LyricsStudioPanel.NarrowBodyWidth);
    }

    // ── The coverage bar: one star column per format, sized by its count ──

    private void OnCoverageBarAttached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (sender is not Grid bar || DataContext is not LyricsStudioPageViewModel page) return;
        void OnPage(object? s, PropertyChangedEventArgs a)
        {
            if (a.PropertyName == nameof(LyricsStudioPageViewModel.Counts)) SizeCoverageBar(bar, page);
        }
        page.PropertyChanged += OnPage;
        bar.Tag = (PropertyChangedEventHandler)OnPage;
        SizeCoverageBar(bar, page);
    }

    private void OnCoverageBarDetached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (sender is Grid { Tag: PropertyChangedEventHandler handler } bar && DataContext is LyricsStudioPageViewModel page)
        {
            page.PropertyChanged -= handler;
            bar.Tag = null;
        }
    }

    /// <summary>Word timings, line timings, plain only, then the empty track for no lyrics.</summary>
    internal static void SizeCoverageBar(Grid bar, LyricsStudioPageViewModel page)
    {
        var counts = page.Counts.Select(c => Math.Max(0, c.Count)).ToList();
        while (counts.Count < 4) counts.Add(0);
        bar.ColumnDefinitions = new ColumnDefinitions(string.Join(",", counts.Take(4).Select(c => $"{c}*")));
    }
}

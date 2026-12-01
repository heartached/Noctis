using System.Collections;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Noctis.Views;

/// <summary>
/// A ranked list of <see cref="ViewModels.StatsArtistTile"/> or <see cref="ViewModels.StatsRankRow"/>
/// rows, shared by Settings › Statistics and the Statistics page.
/// </summary>
public partial class StatsTopList : UserControl
{
    public static readonly StyledProperty<string?> TitleProperty =
        AvaloniaProperty.Register<StatsTopList, string?>(nameof(Title));
    public static readonly StyledProperty<string?> CaptionProperty =
        AvaloniaProperty.Register<StatsTopList, string?>(nameof(Caption));
    public static readonly StyledProperty<string?> ValueHeaderProperty =
        AvaloniaProperty.Register<StatsTopList, string?>(nameof(ValueHeader));
    public static readonly StyledProperty<string?> EmptyTextProperty =
        AvaloniaProperty.Register<StatsTopList, string?>(nameof(EmptyText));
    public static readonly StyledProperty<IEnumerable?> ItemsProperty =
        AvaloniaProperty.Register<StatsTopList, IEnumerable?>(nameof(Items));
    public static readonly StyledProperty<bool> IsLargeProperty =
        AvaloniaProperty.Register<StatsTopList, bool>(nameof(IsLarge));
    public static readonly StyledProperty<Geometry?> PlaceholderProperty =
        AvaloniaProperty.Register<StatsTopList, Geometry?>(nameof(Placeholder));

    /// <summary>"Top Artists".</summary>
    public string? Title { get => GetValue(TitleProperty); set => SetValue(TitleProperty, value); }
    /// <summary>Optional line under the title (the page's period, "Last 30 days").</summary>
    public string? Caption { get => GetValue(CaptionProperty); set => SetValue(CaptionProperty, value); }
    /// <summary>The unit over the count column, said once ("Plays").</summary>
    public string? ValueHeader { get => GetValue(ValueHeaderProperty); set => SetValue(ValueHeaderProperty, value); }
    /// <summary>What an empty list says instead.</summary>
    public string? EmptyText { get => GetValue(EmptyTextProperty); set => SetValue(EmptyTextProperty, value); }
    public IEnumerable? Items { get => GetValue(ItemsProperty); set => SetValue(ItemsProperty, value); }
    /// <summary>The title as a card's own heading (the Statistics page) instead of a small label.</summary>
    public bool IsLarge { get => GetValue(IsLargeProperty); set => SetValue(IsLargeProperty, value); }
    /// <summary>Glyph under a missing cover (albums or songs); artists always use the person.</summary>
    public Geometry? Placeholder { get => GetValue(PlaceholderProperty); set => SetValue(PlaceholderProperty, value); }

    public StatsTopList()
    {
        InitializeComponent();
    }
}

using Avalonia;
using Avalonia.Controls;
using Noctis.Helpers;

namespace Noctis.Views;

/// <summary>
/// One sub-tab's cards inside a Settings tab panel (owner 12-19, layout B). <see cref="SubTab"/> is
/// the sub-tab's key (SettingsViewModel.Sub* constants). SettingsView shows only the picked one
/// (its visibility is the view's, never bind it), every one while a search is typed, and every
/// one of a tab without a strip; the first child, a <c>TextBlock.section-title.subtab-title</c>,
/// shows in those last two cases only (a style on the container's <c>titled</c> class, so its own
/// type must stay its style key). Markup: G:/NoctisWT/SETTINGS_B_HOWTO.md.
/// </summary>
public class SettingsSubTabPage : StackPanel
{
    public static readonly StyledProperty<string?> SubTabProperty =
        AvaloniaProperty.Register<SettingsSubTabPage, string?>(nameof(SubTab));

    public SettingsSubTabPage()
    {
        // The search index tells a card hidden by the sub-tab pick (still a hit) from one the
        // page gates off (not a hit) by this class.
        Classes.Add(SettingsSearchIndex.SubTabPageClass);
    }

    public string? SubTab
    {
        get => GetValue(SubTabProperty);
        set => SetValue(SubTabProperty, value);
    }
}

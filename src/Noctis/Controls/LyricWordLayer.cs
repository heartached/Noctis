using Avalonia.Automation.Peers;
using Avalonia.Controls;

namespace Noctis.Controls;

/// <summary>
/// A lyric line's word layer (the sung words, background vocals, romanization): an ItemsControl
/// that keeps its word cells out of the UI Automation tree. The line's button already reads the
/// whole line; a screen reader gains nothing from one element per word.
/// Lead 12-16: after some word-synced playback, UI Automation failed for the whole window
/// (FindAll: E_FAIL, for good). The cells move from line to line (RecycledCellTemplate), and once
/// a client held a list a cell left, Avalonia set the moved cell's parent to none when that list
/// was asked again, though the cell stood in another line: a break no client walks past. With no
/// peers for the cells, nothing can break. Peers are only made when a client asks: nothing here
/// runs while the lyrics play.
/// </summary>
public class LyricWordLayer : ItemsControl
{
    protected override Type StyleKeyOverride => typeof(ItemsControl);

    protected override AutomationPeer OnCreateAutomationPeer() => new WordLayerPeer(this);

    private sealed class WordLayerPeer(ItemsControl owner) : ItemsControlAutomationPeer(owner)
    {
        protected override IReadOnlyList<AutomationPeer>? GetChildrenCore() => null;
    }
}

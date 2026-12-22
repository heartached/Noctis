using System.Linq;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.LogicalTree;
using Avalonia.Threading;

namespace Noctis.Views;

public partial class SettingsView
{
    /// <summary>
    /// After a language switch the view model rebuilds the drop-downs' choices with their new
    /// labels. A ComboBox drops its selection with the old list, and its binding, which already
    /// holds the new choice, does not hand it over again: the drop-down stayed empty (seen live
    /// 12-19). Once the rebuild is done, every drop-down left without a choice reads its binding
    /// again. Runs for every page, shown or not.
    /// </summary>
    private void RestoreDropDownChoicesSoon() =>
        Dispatcher.UIThread.Post(RestoreDropDownChoices, DispatcherPriority.Background);

    private void RestoreDropDownChoices()
    {
        foreach (var combo in this.GetLogicalDescendants().OfType<ComboBox>())
        {
            if (combo.SelectedItem != null) continue;
            BindingOperations.GetBindingExpressionBase(combo, SelectingItemsControl.SelectedItemProperty)?.UpdateTarget();
        }
    }
}

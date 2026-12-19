using CommunityToolkit.Mvvm.ComponentModel;

namespace Noctis.ViewModels;

public partial class SettingsViewModel
{
    /// <summary>
    /// Counts the times the drop-downs' choices were rebuilt in a new language
    /// (<see cref="RelabelCachedStrings"/>). The view watches it: a ComboBox drops its selection
    /// with the old list and does not take the new choice from its binding again, so after a
    /// language switch most drop-downs showed nothing (seen live 12-19: sixteen of them in
    /// German). SettingsView.RestoreDropDownChoices reads each empty one again.
    /// </summary>
    [ObservableProperty] private int _dropDownsRelabeled;
}

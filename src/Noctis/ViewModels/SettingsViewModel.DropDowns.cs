namespace Noctis.ViewModels;

public partial class SettingsViewModel
{
    /// <summary>
    /// The name of the change raised when the drop-downs' choices were rebuilt in a new language
    /// (<see cref="RelabelCachedStrings"/>). The view watches for it: a ComboBox drops its
    /// selection with the old list and does not take the new choice from its binding again, so
    /// after a language switch most drop-downs showed nothing (seen live 12-19: sixteen of them in
    /// German). SettingsView.RestoreDropDownChoices reads each empty one again. A signal only, not
    /// a property: a counter here read as a setting that Reset failed to restore (SettingsResetTests).
    /// </summary>
    internal const string DropDownsRelabeled = nameof(DropDownsRelabeled);
}

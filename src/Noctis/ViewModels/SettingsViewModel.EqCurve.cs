namespace Noctis.ViewModels;

/// <summary>
/// The equalizer card's Save dot (owner 12-12, design A). The curve itself needs nothing
/// from here: EqCurveView listens to <see cref="EqBands"/> and its bands.
/// </summary>
public partial class SettingsViewModel
{
    /// <summary>
    /// The curve on screen is not a saved preset: "Custom" is picked and something is set (a
    /// band's gain or the pre-amp). Save shows a dot then. A flat Custom curve has nothing
    /// worth saving, and a built-in or a saved preset is already kept (a pre-amp moved over a
    /// built-in rides on top of it and is kept with the settings).
    /// </summary>
    public bool HasUnsavedEqCurve =>
        SelectedEqPresetName == EqPresetNames[0]
        && (Math.Abs(EqPreampDb) > 0.0001 || EqBands.Any(b => Math.Abs(b.GainDb) > 0.0001));

    private void RaiseEqCurveChanged() => OnPropertyChanged(nameof(HasUnsavedEqCurve));
}

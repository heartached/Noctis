namespace Noctis.ViewModels;

/// <summary>
/// The Visualizer section: a full-pane live spectrum of what is being heard (Poweramp-style,
/// as asked on Discord), drawn by <c>SpectrumVisualizer</c> over the current cover. The look
/// picker binds the same Settings flags as the lyrics-page visualizer so both surfaces agree
/// and the choice persists.
/// </summary>
public sealed class VisualizerViewModel : ViewModelBase
{
    public VisualizerViewModel(PlayerViewModel player, SettingsViewModel settings)
    {
        Player = player;
        Settings = settings;
    }

    public PlayerViewModel Player { get; }
    public SettingsViewModel Settings { get; }

    /// <summary>What the page shows under the player island: the Gray page under the view's
    /// #A6000000 scrim (VisualizerView's BackdropScrim over NoCoverStage); a cover under the
    /// same scrim is as dark. The island takes its text colours from it on every theme.</summary>
    public static readonly Avalonia.Media.Color StageColor = Avalonia.Media.Color.FromRgb(0x0D, 0x0D, 0x0D);
}

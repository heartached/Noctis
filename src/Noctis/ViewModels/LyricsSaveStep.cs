namespace Noctis.ViewModels;

/// <summary>Steps of the lyrics page's Save Lyrics to File.</summary>
internal enum LyricsSaveStep
{
    /// <summary>A dialog asks before files are replaced.</summary>
    Asking,
    Saved,
    /// <summary>Over, saved or not; always the last step.</summary>
    Ended,
}

/// <summary>Where the player bar shows "Saved" (<see cref="PlayerViewModel.LyricsSaveTick"/>).</summary>
public enum LyricsSaveTick { None, Lrc, Ttml, Button }

namespace Noctis.Views;

/// <summary>
/// Whether now is a moment where a one-off block of the UI thread (the Settings view let go,
/// ~120-170 ms; since 12-13 a page at a time, see SettingsView.ReleaseStepGap) cannot be seen (12-01). Not while the user has touched the app in the last
/// <see cref="InputQuiet"/> (a scroll or a page switch may still be gliding), and not while
/// something on screen moves with the music: the lyrics page or panel, the mini player's lyrics,
/// Cover Flow or the visualizer while a song plays, or a video layer playing. The main window
/// hidden or minimized is always right, unless the mini player shows lyrics to a playing song
/// (it shares the UI thread). Pure; internal for tests.
/// </summary>
internal static class QuietMoment
{
    internal static readonly TimeSpan InputQuiet = TimeSpan.FromSeconds(10);

    internal readonly record struct State(
        bool WindowHidden,
        TimeSpan SinceInput,
        bool Playing,
        bool LyricsOnScreen,
        bool MiniPlayerLyricsOnScreen,
        bool CoverFlowOnScreen,
        bool VisualizerOnScreen,
        bool VideoPlaying);

    internal static bool IsQuiet(in State s)
    {
        if (s.Playing && s.MiniPlayerLyricsOnScreen) return false;
        if (s.WindowHidden) return true;
        if (s.SinceInput < InputQuiet) return false;
        if (s.VideoPlaying) return false;
        return !(s.Playing && (s.LyricsOnScreen || s.CoverFlowOnScreen || s.VisualizerOnScreen));
    }
}

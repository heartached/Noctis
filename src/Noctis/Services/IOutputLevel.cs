namespace Noctis.Services;

/// <summary>
/// Where the user's volume lands after LibVLC: the gapless engine's own output stage
/// (<see cref="GaplessSink.LevelControl"/>, Windows and Linux), or, with the engine off on
/// Windows (LibVLC renders natively), the process audio session (<see cref="WindowsSessionVolume"/>).
/// VlcAudioPlayer drives both the same way: the integer LibVLC volume stays pinned at 100
/// and the float level goes here.
/// </summary>
internal interface IOutputLevel : IDisposable
{
    /// <summary>True when the last <see cref="SetLevel"/> landed on the stream that is rendering.</summary>
    bool HoldsActiveSession { get; }

    /// <summary>
    /// True when a level change is applied per sample and slewed click-free by the target
    /// itself, so the caller writes every slider value straight through. False for the
    /// Windows session, which crackles under big steps and is fed by the player's paced ramp.
    /// </summary>
    bool AppliesPerSample { get; }

    /// <summary>Sets the amplitude level 0..1. Returns false when it could not be applied.</summary>
    bool SetLevel(double level);

    /// <summary>Forgets any cached target so the next <see cref="SetLevel"/> re-resolves it.</summary>
    void Invalidate();
}

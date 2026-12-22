namespace Noctis.Services;

/// <summary>
/// What a recap story plays under its slides: <see cref="RecapMusic"/> in the app (a player of its
/// own, never the main player's queue, and it never logs a play: the story must not inflate the
/// figures it shows); <see cref="NullRecapAudio"/> plays nothing (tests, no audio output).
/// </summary>
public interface IRecapAudio : IDisposable
{
    /// <summary>
    /// A slide came on screen with <paramref name="clip"/> (null: silence, e.g. the end card).
    /// A clip that is <see cref="RecapClip.SameSong"/> as the one playing carries on; another one
    /// starts at its <see cref="RecapClip.StartOffset"/>; <see cref="RecapClip.FadeOut"/> asks the
    /// song to fade out over the slide.
    /// </summary>
    void Cue(RecapClip? clip, TimeSpan slideDuration);

    /// <summary>As <see cref="Cue(RecapClip?, TimeSpan)"/>, and <paramref name="next"/> (the next
    /// slide's song) may be opened ahead, silent, so it sounds the moment its slide comes.</summary>
    void Cue(RecapClip? clip, TimeSpan slideDuration, RecapClip? next) => Cue(clip, slideDuration);

    /// <summary>The story paused (Space, a held pointer) or went on.</summary>
    void SetPaused(bool paused);

    /// <summary>The mute button / M.</summary>
    void SetMuted(bool muted);

    /// <summary>The story closed or replays from the start.</summary>
    void Stop();

    /// <summary>The story's speed (the music is not sped up: only a slide's fade-out follows it).</summary>
    void SetSpeed(double speed) { }

    /// <summary>What the slide's song is doing, for the now-playing chip.</summary>
    RecapMusicState State => RecapMusicState.Playing;
}

/// <summary>The now-playing chip's states (muted is the story's own switch).</summary>
public enum RecapMusicState
{
    /// <summary>The slide's song plays (or is opening).</summary>
    Playing,
    /// <summary>Nothing plays: the file is missing or unreadable, its drive is gone, no output.</summary>
    Silent,
    /// <summary>Exclusive Mode holds the output device: the story stays silent.</summary>
    Exclusive,
}

/// <summary>Plays nothing; remembers the last call so tests can see what would play.</summary>
public sealed class NullRecapAudio : IRecapAudio
{
    public RecapClip? Current { get; private set; }
    public bool Paused { get; private set; }
    public bool Muted { get; private set; }
    public int Cues { get; private set; }

    public void Cue(RecapClip? clip, TimeSpan slideDuration)
    {
        Current = clip;
        Cues++;
    }

    public void SetPaused(bool paused) => Paused = paused;
    public void SetMuted(bool muted) => Muted = muted;
    public void Stop() => Current = null;
    public void Dispose() => Stop();
}

namespace Noctis.Services;

/// <summary>
/// One clip's player: a second LibVLC media player in the app (<see cref="VlcRecapVoice"/>), a
/// fake in tests. Every call returns at once; the opening, pausing and releasing run off the
/// calling thread.
/// </summary>
public interface IRecapVoice : IDisposable
{
    /// <summary>The level, 0-1, applied at the output (click-free); cheap, any thread.</summary>
    void SetGain(float gain);

    void SetPaused(bool paused);

    /// <summary>Nothing more will play: the file is missing or unreadable, the output failed,
    /// or the song ended.</summary>
    bool Failed { get; }

    /// <summary>Waits until <see cref="IDisposable.Dispose"/> has closed the file and the output.</summary>
    bool WaitReleased(TimeSpan timeout);

    /// <summary>The song's first samples reached the output (the fade-in counts from here, not
    /// from the cue: opening a file can take a while). Fakes: at once.</summary>
    bool Sounding => true;
}

/// <summary>Opens clip players (the app: on the main player's LibVLC, see <see cref="VlcRecapVoice"/>).</summary>
public interface IRecapVoiceFactory
{
    /// <summary>A player of <paramref name="path"/> from <paramref name="start"/>, silent until
    /// <see cref="IRecapVoice.SetGain"/>. Null: nothing can play here (no audio output).</summary>
    IRecapVoice? Start(string path, TimeSpan start);
}

/// <summary>What the story needs of the main player (the app: <see cref="RecapMainPlayer"/>).</summary>
public interface IRecapMainPlayer
{
    bool IsPlaying { get; }
    bool IsPaused { get; }
    /// <summary>The loaded song (its identity: a resume only goes to the song the story paused).</summary>
    object? Current { get; }
    /// <summary>The user's volume as an output level, 0-1 (the main player's own curve).</summary>
    float Level { get; }
    /// <summary>Exclusive Mode holds the output device: nothing else can play on it.</summary>
    bool ExclusiveHoldsDevice { get; }
    /// <summary>The app started to exit.</summary>
    bool IsExiting { get; }
    void Pause();
    void Resume();
}

/// <summary>
/// The music under a recap story, as a timeline over a clock: which clip plays, at what level, at
/// which moment of the story. Each slide's song comes from the user's own file (the clip the story
/// names, from its start offset) through a player of its own, never the main player: nothing here
/// touches the queue, the position, the play log or the scrobblers. Neighbouring slides with the
/// same song carry on without a gap; another song cross-fades (600 ms out, 600 ms in); a clip marked
/// <see cref="RecapClip.FadeOut"/> fades out over the last seconds of its slide; a slide with no clip
/// (the end card) fades the music out. Pause / hold stop the clock and the players; mute lets the
/// player go and the clip's position runs on, so unmuting fades the song in where it would be.
/// The main player is paused when the first clip comes and resumed when the story closes, only if
/// the story paused it. A clip that cannot play leaves its slide silent; one log line per story.
/// <para>Thread-safe: the story calls it on the UI thread, <see cref="Pump"/> runs on a timer.</para>
/// </summary>
public sealed class RecapMusic : IRecapAudio
{
    public const double CrossFadeMs = 600;
    public const double MuteFadeMs = 150;
    public const double TailFadeMs = 3000;
    /// <summary>At most this many players at once (one leaving, one coming): a third cuts the oldest.</summary>
    public const int MaxVoices = 2;

    private sealed class Voice
    {
        public required IRecapVoice Player;
        public required string Path;
        public float From;
        public float To;
        public double RampStart;
        public double RampMs;

        /// <summary>The fade-in waits for the first samples (<see cref="IRecapVoice.Sounding"/>).</summary>
        public bool Waiting;

        public float Env(double now) => RampMs <= 0 || now >= RampStart + RampMs
            ? To
            : From + (To - From) * (float)Math.Clamp((now - RampStart) / RampMs, 0, 1);
    }

    private readonly object _gate = new();
    private readonly IRecapVoiceFactory? _voices;
    private readonly IRecapMainPlayer? _main;
    private readonly Func<double> _clock;
    private readonly Action<string>? _log;

    // The story's own time: real milliseconds that stop while paused.
    private double _now;
    private double _lastClock;
    private bool _paused;
    private bool _muted;
    private bool _closed;
    private double _speed = 1;

    private RecapClip? _clip;
    private double _clipStart;           // _now when the clip started at its offset
    private double _tailAt = double.PositiveInfinity;
    private double _tailMs;
    private bool _clipSilent;            // this clip cannot play (until another clip comes)
    private bool _exclusive;
    private bool _yielded;               // the user played the main player during the story

    private Voice? _live;
    private readonly List<Voice> _leaving = new();
    // The next slide's song, opened ahead (paused, silent) so it sounds the moment its slide comes.
    private IRecapVoice? _ahead;
    private RecapClip? _aheadClip;

    private bool _cuedOnce;
    private bool _pausedMain;
    private object? _mainItem;
    private bool _resumedMain;

    private int _started;
    private int _silent;
    private readonly HashSet<Guid> _silentSongs = new();

    public RecapMusic(IRecapVoiceFactory? voices, IRecapMainPlayer? main, Func<double> clock, bool muted = false, Action<string>? log = null)
    {
        _voices = voices;
        _main = main;
        _clock = clock;
        _log = log;
        _muted = muted;
        _lastClock = clock();
    }

    /// <summary>Players started, for the log line and tests.</summary>
    public int Started { get { lock (_gate) return _started; } }
    /// <summary>Players open now (live, fading out and opened ahead).</summary>
    public int Open { get { lock (_gate) return (_live != null ? 1 : 0) + _leaving.Count + (_ahead != null ? 1 : 0); } }
    /// <summary>The story paused the main player (and will resume it on close).</summary>
    public bool PausedMain { get { lock (_gate) return _pausedMain; } }

    public RecapMusicState State
    {
        get
        {
            lock (_gate)
            {
                if (_exclusive) return RecapMusicState.Exclusive;
                if (_clip == null || _clipSilent || _yielded) return RecapMusicState.Silent;
                if (_muted) return RecapMusicState.Playing; // the chip says muted; the clip runs on
                return _live != null && !_live.Player.Failed ? RecapMusicState.Playing : RecapMusicState.Silent;
            }
        }
    }

    private void Tick()
    {
        var clock = _clock();
        var dt = clock - _lastClock;
        _lastClock = clock;
        if (!_paused && dt > 0) _now += dt;
    }

    public void SetSpeed(double speed)
    {
        lock (_gate) _speed = speed > 0 ? speed : 1;
    }

    public void Cue(RecapClip? clip, TimeSpan slideDuration, RecapClip? next)
    {
        lock (_gate)
        {
            Cue(clip, slideDuration);
            Prepare(next);
        }
    }

    /// <summary>Opens <paramref name="next"/> ahead, paused and silent, unless it is the song
    /// playing now or nothing could play it; drops a prepared song that is no longer next.</summary>
    private void Prepare(RecapClip? next)
    {
        if (_closed) return;
        var want = next != null && !next.SameSong(_clip) && !string.IsNullOrEmpty(next.FilePath)
                   && !_muted && !_yielded && _voices != null && _main?.ExclusiveHoldsDevice != true
                   ? next : null;
        if (want != null && _aheadClip != null && Matches(_aheadClip, want)) return;
        DropAhead();
        if (want == null) return;
        IRecapVoice? player;
        try { player = _voices!.Start(want.FilePath!, want.StartOffset); }
        catch { player = null; }
        if (player == null) return;
        player.SetPaused(true);
        player.SetGain(0);
        _started++;
        _ahead = player;
        _aheadClip = want;
    }

    private static bool Matches(RecapClip a, RecapClip b) => a.SameSong(b) && a.StartOffset == b.StartOffset
        && string.Equals(a.FilePath, b.FilePath, StringComparison.OrdinalIgnoreCase);

    private void DropAhead()
    {
        _ahead?.Dispose();
        _ahead = null;
        _aheadClip = null;
    }

    public void Cue(RecapClip? clip, TimeSpan slideDuration)
    {
        lock (_gate)
        {
            if (_closed) return;
            Tick();
            if (clip != null && !_cuedOnce)
            {
                _cuedOnce = true;
                PauseMain();
            }

            var slideMs = Math.Max(1, slideDuration.TotalMilliseconds) / _speed;
            if (clip != null && _clip != null && clip.SameSong(_clip))
            {
                // The same song carries on: no gap, no restart.
                _clip = clip;
                SetTail(clip, slideMs);
                Apply();
                return;
            }

            if (_live != null) Leave(_live, _paused ? 0 : CrossFadeMs);
            _live = null;
            _clip = clip;
            _clipStart = _now;
            _clipSilent = false;
            SetTail(clip, slideMs);
            if (clip != null) StartLive(CrossFadeMs);
            Apply();
        }
    }

    private void SetTail(RecapClip? clip, double slideMs)
    {
        if (clip?.FadeOut == true)
        {
            _tailMs = Math.Min(TailFadeMs, slideMs);
            _tailAt = _now + slideMs - _tailMs;
        }
        else
        {
            _tailAt = double.PositiveInfinity;
            _tailMs = 0;
        }
    }

    private float Tail() => _now <= _tailAt ? 1f
        : _tailMs <= 0 ? 0f : 1f - (float)Math.Clamp((_now - _tailAt) / _tailMs, 0, 1);

    /// <summary>Opens the current clip where it is now, fading in over <paramref name="fadeMs"/>.</summary>
    private void StartLive(double fadeMs)
    {
        if (_clip == null || _muted || _clipSilent || _yielded) return;
        if (_main?.ExclusiveHoldsDevice == true)
        {
            _exclusive = true;
            return;
        }
        _exclusive = false;
        var path = _clip.FilePath;
        IRecapVoice? player = null;
        if (!string.IsNullOrEmpty(path) && _voices != null)
        {
            var at = _clip.StartOffset + TimeSpan.FromMilliseconds(Math.Max(0, _now - _clipStart));
            if (_ahead != null && _aheadClip != null && Matches(_aheadClip, _clip) && at == _clip.StartOffset)
            {
                // Opened ahead: it only has to go on.
                player = _ahead;
                _ahead = null;
                _aheadClip = null;
                if (!_paused) player.SetPaused(false);
            }
            else
            {
                try { player = _voices.Start(path, at); }
                catch { player = null; }
                if (player != null)
                {
                    _started++;
                    if (_paused) player.SetPaused(true);
                }
            }
        }
        if (player == null)
        {
            MarkSilent();
            return;
        }
        player.SetGain(0);
        _live = new Voice { Player = player, Path = path!, From = 0, To = 1, RampStart = _now, RampMs = fadeMs, Waiting = true };
    }

    private void MarkSilent()
    {
        _clipSilent = true;
        if (_clip != null && _silentSongs.Add(_clip.TrackId)) _silent++;
    }

    /// <summary>Fades a player out and lets it go when the fade ends (at once when 0).</summary>
    private void Leave(Voice v, double fadeMs)
    {
        if (fadeMs <= 0)
        {
            v.Player.Dispose();
            return;
        }
        v.From = v.Env(_now) * (ReferenceEquals(v, _live) ? Tail() : 1f);
        v.To = 0;
        v.RampStart = _now;
        v.RampMs = fadeMs;
        _leaving.Add(v);
        while (_leaving.Count + 1 > MaxVoices)
        {
            _leaving[0].Player.Dispose();
            _leaving.RemoveAt(0);
        }
    }

    /// <summary>Writes every player's level: its fade, the slide's tail fade, the main volume.</summary>
    private void Apply()
    {
        var level = 1f;
        try { level = _main?.Level ?? 1f; }
        catch { /* the main player going away: keep full */ }
        for (var i = _leaving.Count - 1; i >= 0; i--)
        {
            var v = _leaving[i];
            if (_now >= v.RampStart + v.RampMs)
            {
                v.Player.Dispose();
                _leaving.RemoveAt(i);
            }
            else v.Player.SetGain(v.Env(_now) * level);
        }
        if (_live is { } live)
        {
            if (live.Player.Failed)
            {
                live.Player.Dispose();
                _live = null;
                MarkSilent();
            }
            else
            {
                if (live.Waiting)
                {
                    // Silent until its first samples come out; then the fade-in starts from zero.
                    live.RampStart = _now;
                    if (live.Player.Sounding) live.Waiting = false;
                }
                live.Player.SetGain(live.Env(_now) * Tail() * level);
            }
        }
    }

    /// <summary>Moves the fades on (the app's timer, every ~25 ms; tests call it by hand).</summary>
    public void Pump()
    {
        lock (_gate)
        {
            if (_closed) return;
            Tick();
            // The user started the main player during the story (a media key, the tray): the
            // story's music steps aside, and the close no longer resumes anything.
            if (_pausedMain && !_yielded && _main?.IsPlaying == true)
            {
                _yielded = true;
                _pausedMain = false;
                if (_live != null) Leave(_live, MuteFadeMs);
                _live = null;
                DropAhead();
            }
            Apply();
        }
    }

    public void SetPaused(bool paused)
    {
        lock (_gate)
        {
            if (_closed || _paused == paused) return;
            Tick();
            _paused = paused;
            if (paused)
            {
                // A fade-out has nothing left to say once the story holds: let it go now.
                foreach (var v in _leaving) v.Player.Dispose();
                _leaving.Clear();
            }
            _live?.Player.SetPaused(paused);
            Apply();
        }
    }

    public void SetMuted(bool muted)
    {
        lock (_gate)
        {
            if (_closed || _muted == muted) return;
            Tick();
            _muted = muted;
            if (muted)
            {
                if (_live != null) Leave(_live, _paused ? 0 : MuteFadeMs);
                _live = null;
                DropAhead();
            }
            else if (_clip != null && _live == null)
            {
                StartLive(CrossFadeMs);
            }
            Apply();
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            if (_closed) return;
            Tick();
            if (_live != null) Leave(_live, _paused ? 0 : MuteFadeMs);
            _live = null;
            _clip = null;
            _clipSilent = false;
            _tailAt = double.PositiveInfinity;
            DropAhead();
            Apply();
        }
    }

    /// <summary>
    /// Lets go of every player on <paramref name="path"/> (a tag edit wants the file): the slide
    /// goes silent. Returns the players so the caller can wait for their files to close.
    /// </summary>
    public IReadOnlyList<IRecapVoice> Release(string path)
    {
        lock (_gate)
        {
            var gone = new List<IRecapVoice>();
            bool Same(Voice v) => string.Equals(Full(v.Path), Full(path), StringComparison.OrdinalIgnoreCase);
            for (var i = _leaving.Count - 1; i >= 0; i--)
            {
                if (!Same(_leaving[i])) continue;
                _leaving[i].Player.Dispose();
                gone.Add(_leaving[i].Player);
                _leaving.RemoveAt(i);
            }
            if (_ahead != null && _aheadClip?.FilePath is { } aheadPath
                && string.Equals(Full(aheadPath), Full(path), StringComparison.OrdinalIgnoreCase))
            {
                gone.Add(_ahead);
                DropAhead();
            }
            if (_live != null && Same(_live))
            {
                _live.Player.Dispose();
                gone.Add(_live.Player);
                _live = null;
                MarkSilent();
            }
            return gone;
        }
    }

    private static string Full(string path)
    {
        try { return Path.GetFullPath(path); }
        catch { return path; }
    }

    /// <summary>The app began to exit: the music stops now and the main player stays paused.</summary>
    public void OnAppExiting()
    {
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
            _pausedMain = false;
            ReleaseAll();
        }
    }

    private void ReleaseAll()
    {
        DropAhead();
        _live?.Player.Dispose();
        _live = null;
        foreach (var v in _leaving) v.Player.Dispose();
        _leaving.Clear();
    }

    private void PauseMain()
    {
        if (_main == null) return;
        try
        {
            if (!_main.IsPlaying) return;
            _mainItem = _main.Current;
            _main.Pause();
            _pausedMain = true;
        }
        catch { /* the main player is its own business */ }
    }

    /// <summary>The story closed: every player goes, the main player resumes if the story paused it.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            var wasClosed = _closed;
            _closed = true;
            ReleaseAll();
            if (_pausedMain && _main != null)
            {
                _pausedMain = false;
                try
                {
                    // Only the song the story paused, still paused, and not while the app exits.
                    if (!wasClosed && !_main.IsExiting && _main.IsPaused && Equals(_main.Current, _mainItem))
                    {
                        _main.Resume();
                        _resumedMain = true;
                    }
                }
                catch { /* the main player is its own business */ }
            }
            if (_cuedOnce && !wasClosed)
                _log?.Invoke($"clips={_started}, silentSongs={_silent}, exclusive={_exclusive}, muted={_muted}, " +
                             $"yielded={_yielded}, mainResumed={_resumedMain}");
        }
    }
}

using CommunityToolkit.Mvvm.ComponentModel;
using Noctis.Services;

namespace Noctis.Models;

/// <summary>
/// Which duet voice sings a line (iTunes/Gramophone ELRC "v1:"/"v2:"/"v3:" markers).
/// Default covers unmarked lines AND "v1:" — with no opposing voice a lone v1 renders
/// exactly like a plain line (Gramophone downgrades solitary Voice1 the same way).
/// Voice2 right-aligns the line block; Group ("v3:", both singers) centers it.
/// </summary>
public enum LyricVoice
{
    Default,
    Voice2,
    Group,
}

/// <summary>
/// Represents a single line of lyrics, optionally with a timestamp for synced (LRC) lyrics.
/// </summary>
public partial class LyricLine : ObservableObject, LyricRowNotifications.IDeferredNotifier
{
    // Batched while LyricRowNotifications.Defer is open (the desktop catch-up after the
    // Settings sheet); otherwise announced as before.
    protected override void OnPropertyChanged(System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (LyricRowNotifications.TryDefer(this, e)) return;
        base.OnPropertyChanged(e);
    }

    void LyricRowNotifications.IDeferredNotifier.RaiseDeferred(string? propertyName) =>
        base.OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(propertyName));

    /// <summary>Timestamp when this line should be highlighted (null for unsynced lyrics).</summary>
    public TimeSpan? Timestamp { get; set; }

    /// <summary>The lyrics text for this line.</summary>
    public string Text { get; set; } = string.Empty;

    /// <summary>Whether this line is currently active (highlighted during playback).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSweepFocused))]
    private bool _isActive;

    /// <summary>
    /// True while the lyric list glides into this line ahead of its activation
    /// (LyricsTimeline.Lead): the focus ramp already gives it full opacity, so its words
    /// must already show the unsung look — the inactive look draws unsung text at full
    /// brightness, which read as the whole line lit white before its first word.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSweepFocused))]
    private bool _isLeading;

    /// <summary>The word layers show the karaoke look (dim unsung text, the sweep lit on
    /// top): the line is active, or the list is leading into it.</summary>
    public bool IsSweepFocused => IsActive || IsLeading;

    /// <summary>
    /// Display opacity based on distance from active line (1.0=active, 0.25=next, 0.0=hidden).
    /// Defaults to 1.0 so all lines are visible before sync starts and for unsynced lyrics.
    /// </summary>
    [ObservableProperty]
    private double _lineOpacity = 1.0;

    /// <summary>Whether this line should accept pointer/click events (false when opacity is 0).</summary>
    [ObservableProperty]
    private bool _isClickable = true;

    /// <summary>
    /// Gaussian blur radius applied to inactive lines (depth-of-field, Apple Music style).
    /// Driven by distance from the active line. 0 on the active line; rises with distance.
    /// </summary>
    [ObservableProperty]
    private double _blurRadius;

    /// <summary>Whether this line is a "..." dots placeholder: the intro before the first
    /// lyric, or an instrumental interlude (<see cref="IsInterlude"/>).</summary>
    public bool IsIntroPlaceholder { get; set; }

    /// <summary>A placeholder inserted into a long instrumental gap mid-song
    /// (LrcParser.InsertInterludePlaceholders); <see cref="IsIntroPlaceholder"/> is set too,
    /// so every consumer that skips the intro dots skips these.</summary>
    public bool IsInterlude { get; set; }

    /// <summary>
    /// When the source has an empty timed line ("[03:54.74]" with no text: LRCLIB marks an
    /// instrumental break so) between the line before and this one, its time; null when none.
    /// The empty line itself is no line of the list: it starts the break's dots
    /// (LrcParser.InsertInterludePlaceholders), leaves a blank row on the Plain tab, and is
    /// written back where it was when the lines are serialized (TtmlParser.ToLrc).
    /// </summary>
    public TimeSpan? BlankLineBefore { get; set; }

    /// <summary>
    /// On the last timed line only: the time of an empty timed line after it with no line
    /// following (a trailing end marker, "[03:24.00]" alone at the end of the file); null when
    /// none. Nothing on the page uses it; it is written back after the line when the lines are
    /// serialized (TtmlParser.ToLrc), so the sync editor opened from the lyrics page keeps it.
    /// </summary>
    public TimeSpan? BlankLineAfter { get; set; }

    /// <summary>
    /// How far through its gap an active dots placeholder is, 0..1 (its start to the next
    /// line's start); NaN while it is not active. The dots fill one after another with it
    /// (LyricsTimeline drives it every frame).
    /// </summary>
    [ObservableProperty]
    private double _interludeProgress = double.NaN;

    /// <summary>Duet voice for this line (Apple Music duet layout). Views bind through the LyricVoice* converters.</summary>
    public LyricVoice Voice { get; set; }

    /// <summary>
    /// The line reads right to left (plugin API 1.5: a lyrics effect decides it): its word rows
    /// run from the right, it sits against the right edge and its words fill from the right.
    /// Set with <see cref="SetRightToLeft"/>, which passes it on to the line's words.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Side))]
    [NotifyPropertyChangedFor(nameof(TransliterationSide))]
    private bool _isRightToLeft;

    /// <summary>
    /// The edge the line's block and its secondary rows (adlibs, romanization, translation) sit
    /// against, as a voice for the LyricVoice* converters: <see cref="Voice"/>, mirrored for a
    /// right-to-left line (#269: an English translation under a Persian line sits on the right).
    /// </summary>
    public LyricVoice Side => IsRightToLeft ? Mirror(Voice) : Voice;

    /// <summary>The word-timed romanization reads right to left by its own text (a Latin
    /// romanization of a Persian line does not); set with <see cref="TransliterationWords"/>.</summary>
    public bool TransliterationIsRightToLeft { get; private set; }

    /// <summary>The romanization row's word alignment: its words are laid out in their own
    /// direction (LyricWrapPanel mirrors the slots of a right-to-left row), the row still on
    /// <see cref="Side"/>.</summary>
    public LyricVoice TransliterationSide => TransliterationIsRightToLeft ? Mirror(Side) : Side;

    private static LyricVoice Mirror(LyricVoice voice) => voice switch
    {
        LyricVoice.Default => LyricVoice.Voice2,
        LyricVoice.Voice2 => LyricVoice.Default,
        _ => voice,
    };

    /// <summary>Sets <see cref="IsRightToLeft"/> on the line and on the words of its main and
    /// background layers; the romanization keeps its own direction.</summary>
    public void SetRightToLeft(bool value)
    {
        IsRightToLeft = value;
        Mark(Words);
        Mark(BackgroundWords);
        void Mark(IReadOnlyList<WordTiming>? words)
        {
            if (words is null) return;
            foreach (var w in words) w.IsRightToLeft = value;
        }
    }

    /// <summary>Whether these lyrics are synced (have timestamps).</summary>
    public bool IsSynced => Timestamp.HasValue;

    /// <summary>Line end timestamp (Lyricsfile). Null when unknown; used to bound the last word's highlight.</summary>
    public TimeSpan? EndTimestamp { get; set; }

    /// <summary>Optional per-word timing for karaoke-style highlighting. Null when only line-level sync is available.</summary>
    public IReadOnlyList<WordTiming>? Words
    {
        get => _words;
        set
        {
            _words = value;
            ComputeWordEmphasis(_words, EndTimestamp);
        }
    }
    private IReadOnlyList<WordTiming>? _words;

    /// <summary>
    /// Background vocals / adlibs (Apple Music "x-bg") sung alongside or after this
    /// line — rendered as a smaller karaoke row under the main words. Null when the
    /// line has none. Stored without brackets (owner 12-10: "T.L.C.", not "(T.L.C.)"):
    /// the readers use them to find an adlib before they get here, and TtmlParser.ToLrc
    /// writes an adlib-only line's back so it is still read as one.
    /// </summary>
    public IReadOnlyList<WordTiming>? BackgroundWords
    {
        get => _backgroundWords;
        set
        {
            _backgroundWords = WithoutBrackets(value);
            ComputeWordEmphasis(_backgroundWords, BackgroundEndTimestamp);
        }
    }
    private IReadOnlyList<WordTiming>? _backgroundWords;

    private static bool IsBracket(char c) => c is '(' or ')' or '（' or '）';

    /// <summary>The words with every round bracket taken out (ASCII and full-width), each changed
    /// word keeping what was written (<see cref="WordTiming.SourceText"/>) for the writers. A word
    /// left with no letters is dropped, its text joining a neighbour's written text; a syllable's
    /// character count shrinks by the brackets it held, so the sweep keeps its clocks. The same
    /// list when nothing had a bracket; null when nothing is left.</summary>
    internal static IReadOnlyList<WordTiming>? WithoutBrackets(IReadOnlyList<WordTiming>? words)
    {
        if (words == null || !words.Any(w => w.Text.Any(IsBracket))) return words;
        var kept = new List<WordTiming>(words.Count);
        var pending = ""; // bracket-only words before the next kept word ("( ")
        foreach (var word in words)
        {
            var written = word.SourceText ?? word.Text;
            var writtenSyllables = word.SourceText != null ? word.SourceSyllables : word.Syllables;
            var text = new string(word.Text.Where(c => !IsBracket(c)).ToArray());
            if (text.Trim().Length == 0)
            {
                // An opening one waits for the word after it; a closing one joins the word before.
                if (kept.Count > 0 && !written.Any(c => c is '(' or '（'))
                {
                    var last = kept[^1];
                    var lastText = last.Text;
                    if (text.Length > 0 && !char.IsWhiteSpace(lastText[^1])) lastText += " ";
                    kept[^1] = Copy(last, lastText, last.Syllables,
                        (last.SourceText ?? last.Text) + written, null);
                }
                else pending += written;
                continue;
            }
            var changed = text != word.Text || pending.Length > 0;
            kept.Add(changed
                ? Copy(word, text, Shrink(word), pending + written, pending.Length > 0 ? null : writtenSyllables)
                : word);
            pending = "";
        }
        return kept.Count > 0 ? kept : null;

        static WordTiming Copy(WordTiming w, string text, IReadOnlyList<WordSyllable>? syllables,
            string written, IReadOnlyList<WordSyllable>? writtenSyllables) =>
            new()
            {
                Text = text, Start = w.Start, End = w.End, Syllables = syllables,
                SourceText = written, SourceSyllables = writtenSyllables,
            };

        // Each syllable covers the next Length characters of the word; it loses the brackets
        // among them. Emptied syllables go; one left is an ordinary word.
        static IReadOnlyList<WordSyllable>? Shrink(WordTiming w)
        {
            if (w.Syllables is not { Count: > 0 } syllables) return null;
            var result = new List<WordSyllable>(syllables.Count);
            var at = 0;
            foreach (var s in syllables)
            {
                var removed = 0;
                for (var i = at; i < at + s.Length && i < w.Text.Length; i++)
                    if (IsBracket(w.Text[i])) removed++;
                at += s.Length;
                if (s.Length - removed > 0) result.Add(s with { Length = s.Length - removed });
            }
            return result.Count > 1 ? result : null;
        }
    }

    /// <summary>End of the background vocal; bounds its last word's highlight. Set before <see cref="BackgroundWords"/>.</summary>
    public TimeSpan? BackgroundEndTimestamp { get; set; }

    /// <summary>
    /// Translation of this line (Apple TTML &lt;iTunesMetadata&gt;&lt;translations&gt;, issue #78) —
    /// rendered as static small text under the line. Null when the line has none.
    /// </summary>
    public string? Translation { get; set; }

    /// <summary>
    /// Romanization of this line (Apple TTML &lt;transliterations&gt;) when it carries no word
    /// timing — rendered as static small text under the line. Null when the line has none.
    /// </summary>
    public string? Transliteration { get; set; }

    /// <summary>
    /// Word-timed romanization — rendered as a smaller karaoke row under the line, driven
    /// like <see cref="BackgroundWords"/>. Null when the line has none.
    /// </summary>
    public IReadOnlyList<WordTiming>? TransliterationWords
    {
        get => _transliterationWords;
        set
        {
            _transliterationWords = value;
            ComputeWordEmphasis(_transliterationWords, TransliterationEndTimestamp);
            var rtl = value is { Count: > 0 } && Helpers.RightToLeftScript.StartsRightToLeft(string.Concat(value.Select(w => w.Text)));
            TransliterationIsRightToLeft = rtl;
            if (value != null)
                foreach (var w in value) w.IsRightToLeft = rtl;
        }
    }
    private IReadOnlyList<WordTiming>? _transliterationWords;

    /// <summary>End of the romanization layer; bounds its last word's highlight. Set before <see cref="TransliterationWords"/>.</summary>
    public TimeSpan? TransliterationEndTimestamp { get; set; }

    /// <summary>AMLL's shouldEmphasize floor: a held note is at least 1s of vocal.</summary>
    internal const double EmphasisFloorMs = 1000;

    /// <summary>
    /// Floor for a mid-line word that ends in punctuation and runs straight into the next
    /// word's start (every ELRC mid-line word: its end IS the next start, so the span
    /// includes any rest). Measured on 50,695 word-timed Latin lines of the AMLL TTML DB,
    /// where true word ends are known: such words are sung for a median 80% of that span
    /// (plain words 100%) — the breath sits after the comma. Asking 1.6 s of them cut the
    /// false held notes by a third (2549 → 1659) for 4% of the real ones.
    /// </summary>
    internal const double EmphasisRestAfterPunctuationMs = 1600;

    /// <summary>Gaps up to this long between one word's end and the next one's start still
    /// carry the sweep's soft edge straight across (TTML phrases have tiny gaps between
    /// words); longer ones are rests the edge must not straddle.</summary>
    internal const double SweepAbutToleranceMs = 80;

    private static void ComputeWordEmphasis(IReadOnlyList<WordTiming>? words, TimeSpan? lineEnd)
    {
        if (words == null || words.Count == 0) return;

        for (int i = 0; i < words.Count; i++)
        {
            var w = words[i];
            var next = i + 1 < words.Count ? words[i + 1] : null;
            var end = w.End ?? next?.Start ?? lineEnd;
            var duration = end.HasValue ? (end.Value - w.Start).TotalMilliseconds : 0;
            w.HeldDurationMs = duration;
            w.IsLastInLine = next == null;

            // Sweep edges: a word after a rest (or first) starts its soft edge from dark,
            // a word before a rest (or last) finishes it by its own end.
            w.SweepLeadIn = i == 0 || !Abuts(words[i - 1], w);
            w.SweepTrailOut = next == null || !Abuts(w, next);

            // AMLL shouldEmphasize: at least 1s, and CJK cells (one character each, the
            // parser never merges them) gate on duration alone while Latin words must be
            // 2–7 characters. No cadence-relative gate: on the AMLL TTML DB it kept
            // precision flat (0.881 vs 0.880) and dropped a fifth of the real held notes
            // in Latin lines (recall 0.80) and over half with CJK (0.47).
            var text = w.Text.Trim();
            var abutsNext = next != null && (w.End == null || w.End.Value >= next.Start);
            var floor = abutsNext && EndsInPunctuation(text) ? EmphasisRestAfterPunctuationMs : EmphasisFloorMs;
            var emphasis = text.Length > 0 && SizeOk(text.Length, IsCjkish(text)) && duration >= floor;

            // AMLL also emphasizes a merged Latin word when one of its syllables is a
            // held note by itself ("No-o-o-o" carries the hold in one syllable).
            if (!emphasis && w.Syllables is { Count: > 1 } syllables && !IsCjkish(text))
            {
                for (int s = 0; s < syllables.Count && !emphasis; s++)
                {
                    var syl = syllables[s];
                    var sylEnd = syl.End ?? (s + 1 < syllables.Count ? syllables[s + 1].Start : end);
                    emphasis = sylEnd.HasValue && SizeOk(syl.Length, false)
                        && (sylEnd.Value - syl.Start).TotalMilliseconds >= EmphasisFloorMs;
                }
            }
            w.IsEmphasis = emphasis;
        }
    }

    private static bool SizeOk(int length, bool cjk) => cjk ? length > 0 : length is >= 2 and <= 7;

    private static bool Abuts(WordTiming a, WordTiming b) =>
        a.End is not { } end || (b.Start - end).TotalMilliseconds <= SweepAbutToleranceMs;

    // Closing punctuation where a singer breathes. Apostrophes and hyphens are elisions
    // ("goin'", "me-e-e"), not rests.
    private static bool EndsInPunctuation(string text) =>
        text.Length > 0 && ",.!?;:…)\"”，。！？；：、）」』".Contains(text[^1]);

    // Matches the ELRC parser's CJK boundary (chars from the CJK radicals block up).
    private static bool IsCjkish(string text)
    {
        foreach (var c in text)
            if (c >= '⺀') return true;
        return false;
    }

    /// <summary>True when the line has word-level timing data.</summary>
    public bool HasWords => Words != null && Words.Count > 0;

    /// <summary>True when the line carries a word-timed background vocal.</summary>
    public bool HasBackgroundWords => BackgroundWords != null && BackgroundWords.Count > 0;

    /// <summary>True when the view should render the background-vocal karaoke row.</summary>
    public bool ShowBackgroundWords => HasBackgroundWords && !IsIntroPlaceholder;

    /// <summary>True when the line carries a word-timed romanization.</summary>
    public bool HasTransliterationWords => TransliterationWords != null && TransliterationWords.Count > 0;

    /// <summary>True when the line carries a romanization, timed or not.</summary>
    public bool HasTransliteration => HasTransliterationWords || !string.IsNullOrWhiteSpace(Transliteration);

    /// <summary>True when the line carries a translation.</summary>
    public bool HasTranslation => !string.IsNullOrWhiteSpace(Translation);

    /// <summary>True when the view should render the romanization karaoke row.</summary>
    public bool ShowTransliterationWords => HasTransliterationWords && !IsIntroPlaceholder;

    /// <summary>True when the view should render the untimed romanization text.</summary>
    public bool ShowTransliterationText => HasTransliteration && !HasTransliterationWords && !IsIntroPlaceholder;

    /// <summary>True when the view should render the translation text.</summary>
    public bool ShowTranslation => HasTranslation && !IsIntroPlaceholder;

    /// <summary>
    /// True when the line's entire content is a background vocal (e.g. a TTML paragraph
    /// holding only an x-bg span). <see cref="Text"/> then carries the bg text for the
    /// Unsync tab, but the main line layer must not render it — only the small bg row.
    /// </summary>
    public bool IsBackgroundOnly { get; set; }

    /// <summary>
    /// True when the view should render the per-word karaoke layer. Word-timed lines
    /// render this layer whether active or not, so the wrap geometry never changes
    /// when a line activates (the old TextBlock↔WrapPanel swap caused visible reflow).
    /// </summary>
    public bool ShowWords => HasWords && !IsIntroPlaceholder;

    /// <summary>
    /// The word layer is built for this line (the default). Very long word-timed lyrics keep
    /// it only near the sung line (LyricsViewModel); elsewhere the view draws the line at rest
    /// with one control laid out the same way (KaraokeRestingWords), because a whole
    /// audiobook of word cells froze the page and starved the audio (10-28).
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LiveWords), nameof(ShowLiveWords), nameof(ShowRestingWords))]
    private bool _isWordLayerLive = true;

    /// <summary><see cref="Words"/> while the word layer is built, else null (no cells).</summary>
    public IReadOnlyList<WordTiming>? LiveWords => IsWordLayerLive ? Words : null;

    /// <summary>The view renders the per-word karaoke layer (<see cref="ShowWords"/>, built).</summary>
    public bool ShowLiveWords => ShowWords && IsWordLayerLive;

    /// <summary>The view renders the line's words at rest in one control instead.</summary>
    public bool ShowRestingWords => ShowWords && !IsWordLayerLive;

    /// <summary>True when the view should render the normal line-level text (not intro, no word timings, not a bg-only line).</summary>
    public bool ShowLineText => !IsIntroPlaceholder && !HasWords && !IsBackgroundOnly;

    /// <summary>Index of the currently-singing word in <see cref="Words"/>. -1 = before line, Words.Count = after line.</summary>
    [ObservableProperty]
    private int _currentWordIndex = -1;

    partial void OnCurrentWordIndexChanged(int value) => ApplyWordIndex(Words, value);

    /// <summary>Index of the currently-singing background word. -1 = before, count = after.</summary>
    [ObservableProperty]
    private int _backgroundWordIndex = -1;

    partial void OnBackgroundWordIndexChanged(int value) => ApplyWordIndex(BackgroundWords, value);

    /// <summary>Index of the currently-singing romanization word. -1 = before, count = after.</summary>
    [ObservableProperty]
    private int _transliterationWordIndex = -1;

    partial void OnTransliterationWordIndexChanged(int value) => ApplyWordIndex(TransliterationWords, value);

    private static void ApplyWordIndex(IReadOnlyList<WordTiming>? words, int value)
    {
        if (words == null) return;
        for (int i = 0; i < words.Count; i++)
        {
            var w = words[i];
            var isCurrent = i == value;
            var isPast = i < value;
            if (w.IsCurrent != isCurrent) w.IsCurrent = isCurrent;
            if (w.IsPast != isPast) w.IsPast = isPast;

            // Snap Progress for words outside the band's reach; the timeline drives the
            // current word AND its immediate neighbours per tick (the feathered edge
            // straddles token boundaries, so ±1 words carry the same front's values
            // past [0..1] — see LyricsTimeline.DriveWordLayer).
            var snap = isPast
                ? KaraokeSweep.InertPast
                : (isCurrent ? w.Progress : KaraokeSweep.InertFuture);
            if (w.Progress != snap) w.Progress = snap;
        }
    }
}

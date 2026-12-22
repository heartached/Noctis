using System.Runtime.InteropServices;

namespace Noctis.Models;

/// <summary>
/// One rename or merge of a genre (Discord, Halil 12-17): songs whose genre reads
/// <see cref="From"/> show <see cref="To"/>. A rule inside Noctis only (settings,
/// <see cref="AppSettings.GenreAliases"/>); no file is ever re-tagged.
/// </summary>
public sealed class GenreAlias : IJsonExtensible
{
    /// <summary>Members a newer Noctis saved that this build does not know (GitHub #230, #245).</summary>
    [System.Text.Json.Serialization.JsonExtensionData]
    public Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    /// <summary>The genre as tagged (or as an earlier rule shows it).</summary>
    public string From { get; set; } = string.Empty;

    /// <summary>The genre it shows as.</summary>
    public string To { get; set; } = string.Empty;

    public GenreAlias() { }

    public GenreAlias(string from, string to)
    {
        From = from;
        To = to;
    }
}

/// <summary>
/// Discord (Halil, 12-17) "quick Rename / Merge &amp; alias tools to clean messy tags": what a
/// genre shows as, applied where every genre is read (<see cref="GenreSeparators"/>: after a
/// genre tag is split, each genre goes through the rules, then repeats drop). Two parts:
/// <list type="bullet">
/// <item>Renames and merges (<see cref="GenreAlias"/>, made on the Genres page): A shows as B.
/// They chain (A→B, later B→C: A shows C), never loop, and ignore case.</item>
/// <item><see cref="MergeSpellings"/> (Settings › Library, off by default): names that differ only
/// in hyphens, spaces and case ("Hip-Hop", "Hip Hop", "hip hop") are one genre, shown in the
/// spelling most songs use (<see cref="UpdateSpellings"/>, ties by ordinal order, so it stays
/// the same between starts).</item>
/// </list>
/// Read-time only like the separators: the stored <see cref="Track.Genre"/>, Edit Info and every
/// tag write keep the file's own text. Process-wide like <see cref="GenreSeparators"/>;
/// SettingsViewModel (desktop), LibraryService (settings load) and the phone configure it.
/// </summary>
public static class GenreRules
{
    private static readonly object Gate = new();
    private static State _state = State.Empty;
    private static int _version;

    /// <summary>The rules in effect, oldest first (a fresh list each read).</summary>
    public static IReadOnlyList<GenreAlias> Aliases => Volatile.Read(ref _state).Aliases.Select(a => new GenreAlias(a.From, a.To)).ToList();

    /// <summary>"Treat Hip-Hop and Hip Hop as one" is on.</summary>
    public static bool MergeSpellings => Volatile.Read(ref _state).MergeSpellings;

    /// <summary>Bumps whenever what a genre shows as may have changed.</summary>
    public static int Version => Volatile.Read(ref _version);

    /// <summary>The state readers use, or null when there is nothing to apply (the fast path).</summary>
    internal static State? Active
    {
        get
        {
            var s = Volatile.Read(ref _state);
            return s.IsEmpty ? null : s;
        }
    }

    /// <summary>Applies a rule list and the spelling switch (a null list keeps the current
    /// rules). No-op, and no version bump, when nothing changed. A loop or a blank entry in a
    /// hand-edited file is dropped.</summary>
    public static void Configure(IEnumerable<GenreAlias>? aliases, bool mergeSpellings)
    {
        lock (Gate)
        {
            var current = _state;
            var normalized = aliases == null ? current.Aliases : Normalize(aliases, mergeSpellings);
            if (mergeSpellings == current.MergeSpellings && SameRules(normalized, current.Aliases)) return;
            // The spellings found under the old rules hold until the next UpdateSpellings.
            Volatile.Write(ref _state, mergeSpellings
                ? new State(normalized, true, current.Spellings, current.Observed)
                : new State(normalized, false, null, null));
            Interlocked.Increment(ref _version);
        }
    }

    /// <summary>No rules, spellings apart (tests and Settings' reset).</summary>
    public static void Reset() => Configure(Array.Empty<GenreAlias>(), mergeSpellings: false);

    /// <summary>
    /// With <see cref="MergeSpellings"/> on, picks each genre's shown spelling: the one most of
    /// <paramref name="tracks"/> carry (after the renames), ties by ordinal order. LibraryService
    /// runs it on every index rebuild, so the pick follows the library. No version bump when the
    /// picks did not change.
    /// </summary>
    public static void UpdateSpellings(IEnumerable<Track> tracks)
    {
        var s = Volatile.Read(ref _state);
        if (!s.MergeSpellings) return;
        // Songs a genre value first (an album's songs share theirs): each value is split once.
        var values = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var track in tracks)
        {
            var value = track.Genre;
            if (string.IsNullOrWhiteSpace(value)) continue;
            ref var songs = ref CollectionsMarshal.GetValueRefOrAddDefault(values, value, out _);
            songs++;
        }
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var lookup = counts.GetAlternateLookup<ReadOnlySpan<char>>();
        // Every spelling met, for the per-song table (State: one ordinal ignore-case lookup a genre).
        var observed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (value, songs) in values)
        {
            foreach (var part in GenreSeparators.Split(value, applyRules: false))
            {
                observed.Add(part);
                var name = s.ResolveAlias(part) ?? part;
                ref var n = ref CollectionsMarshal.GetValueRefOrAddDefault(lookup, name, out _);
                n += songs;
            }
        }
        var best = new Dictionary<string, (string Name, int Count)>(LooseComparer.Instance);
        foreach (var (name, count) in counts)
        {
            if (!best.TryGetValue(name, out var b) || count > b.Count
                || (count == b.Count && string.CompareOrdinal(name, b.Name) < 0))
                best[name] = (name, count);
        }
        var spellings = new Dictionary<string, string>(best.Count, LooseComparer.Instance);
        foreach (var (key, pick) in best) spellings[key] = pick.Name;

        lock (Gate)
        {
            if (!ReferenceEquals(_state, s) && !_state.MergeSpellings) return;
            var target = _state;
            if (target.Spellings != null && SameSpellings(target.Spellings, spellings)
                && target.Observed != null && observed.IsSubsetOf(target.Observed)) return;
            Volatile.Write(ref _state, new State(target.Aliases, target.MergeSpellings, spellings, observed));
            Interlocked.Increment(ref _version);
        }
    }

    // ── Reading ──

    /// <summary>What <paramref name="genre"/> shows as (trimmed; itself when no rule applies).</summary>
    public static string Shown(string? genre)
    {
        var trimmed = genre?.Trim() ?? string.Empty;
        return Active?.Resolve(trimmed) ?? trimmed;
    }

    /// <summary>True when two shown genres are one genre: case-insensitive, and ignoring hyphens
    /// and spaces while <see cref="MergeSpellings"/> is on.</summary>
    public static bool SameName(string? a, string? b)
    {
        var s = Volatile.Read(ref _state);
        var x = (a ?? string.Empty).AsSpan().Trim();
        var y = (b ?? string.Empty).AsSpan().Trim();
        if (s.Same(x, y)) return true;
        if (!s.MergeSpellings) return false;
        // "hip-hop" and "Hip Hop" picked as one: compare what each shows as.
        var sx = s.Resolve(x);
        var sy = s.Resolve(y);
        return s.Same(sx != null ? sx.AsSpan() : x, sy != null ? sy.AsSpan() : y)
               || LooseComparer.SpanEquals(x, y);
    }

    [ThreadStatic] private static string[]? t_targets, t_shownTargets;
    [ThreadStatic] private static State? t_targetsState;

    /// <summary>
    /// <paramref name="genres"/> as they show (trimmed, through the rules), for a check run on
    /// every song (radio, Autoplay, mixes with one seed's genres). The last answer is kept per
    /// thread while the array, its items and the rules are the same, so each song costs one
    /// lookup a genre of its own, not one a seed genre too. The array itself when no rule applies.
    /// </summary>
    internal static string[] ShownTargets(string[] genres)
    {
        var state = Active;
        if (state == null) return genres;
        var source = t_targets;
        if (ReferenceEquals(t_targetsState, state) && source != null && source.Length == genres.Length)
        {
            var same = true;
            for (var i = 0; i < genres.Length && same; i++) same = ReferenceEquals(source[i], genres[i]);
            if (same) return t_shownTargets!;
        }
        var shown = new string[genres.Length];
        for (var i = 0; i < genres.Length; i++)
        {
            var g = genres[i]?.Trim() ?? string.Empty;
            shown[i] = state.Resolve(g) ?? g;
        }
        t_targets = (string[])genres.Clone();
        t_shownTargets = shown;
        t_targetsState = state;
        return shown;
    }

    /// <summary>The comparer the shown genres group by (see <see cref="SameName"/>): ignoring case;
    /// hyphens and spaces too while one spelling is on but not picked yet.</summary>
    public static IEqualityComparer<string> NameComparer
    {
        get
        {
            var s = Volatile.Read(ref _state);
            return s.LooseSame ? LooseComparer.Instance : StringComparer.OrdinalIgnoreCase;
        }
    }

    /// <summary>True when some rule ends in <paramref name="shown"/> (the menu's Undo).</summary>
    public static bool HasRuleInto(string? shown) => LastRuleInto(shown) != null;

    /// <summary>The newest rule that ends in <paramref name="shown"/> (what Undo takes back), or null.</summary>
    public static GenreAlias? LastRuleInto(string? shown)
    {
        var aliases = Volatile.Read(ref _state).Aliases;
        var i = LastRuleInto(aliases, shown);
        return i < 0 ? null : new GenreAlias(aliases[i].From, aliases[i].To);
    }

    // ── Editing (pure: the caller applies the result through Settings) ──

    /// <summary>
    /// <paramref name="current"/> with "<paramref name="from"/> shows as <paramref name="to"/>"
    /// added. A rule for the same name is replaced; a chain back to <paramref name="from"/>
    /// (B→A, then A renamed B) loses its link out of <paramref name="to"/>, so it never loops.
    /// The same list when there is nothing to change.
    /// </summary>
    public static IReadOnlyList<GenreAlias> WithRule(IReadOnlyList<GenreAlias> current, string? from, string? to)
    {
        var f = from?.Trim() ?? string.Empty;
        var t = to?.Trim() ?? string.Empty;
        if (f.Length == 0 || t.Length == 0 || string.Equals(f, t, StringComparison.Ordinal)) return current;
        var comparer = Volatile.Read(ref _state).Comparer;
        var list = current.Where(a => !comparer.Equals(a.From.Trim(), f)).Select(a => new GenreAlias(a.From, a.To)).ToList();
        if (!comparer.Equals(f, t) && comparer.Equals(Follow(list, t, comparer), f))
            list.RemoveAll(a => comparer.Equals(a.From.Trim(), t));
        list.Add(new GenreAlias(f, t));
        return list;
    }

    /// <summary>
    /// <paramref name="current"/> without the newest rule that ends in <paramref name="shown"/>
    /// (Undo peels one step: after A→B and B→C, Undo on C brings B back). <paramref name="removed"/>
    /// is that rule, null (and the same list) when there is none.
    /// </summary>
    public static IReadOnlyList<GenreAlias> WithoutLastRuleInto(IReadOnlyList<GenreAlias> current, string? shown, out GenreAlias? removed)
    {
        var i = LastRuleInto(current, shown);
        if (i < 0)
        {
            removed = null;
            return current;
        }
        removed = current[i];
        var list = current.ToList();
        list.RemoveAt(i);
        return list;
    }

    private static int LastRuleInto(IReadOnlyList<GenreAlias> aliases, string? shown)
    {
        var s = Volatile.Read(ref _state);
        var name = shown?.Trim() ?? string.Empty;
        if (name.Length == 0) return -1;
        for (var i = aliases.Count - 1; i >= 0; i--)
        {
            var to = aliases[i].To.Trim();
            if (s.Same(to, name) || s.Same(s.Resolve(to) ?? to, name)) return i;
        }
        return -1;
    }

    /// <summary>Where <paramref name="name"/> ends following <paramref name="list"/> (itself when no rule).</summary>
    private static string Follow(IReadOnlyList<GenreAlias> list, string name, IEqualityComparer<string> comparer)
    {
        var cur = name;
        for (var step = 0; step <= list.Count; step++)
        {
            var next = list.FirstOrDefault(a => comparer.Equals(a.From.Trim(), cur));
            if (next == null) return cur;
            var to = next.To.Trim();
            if (comparer.Equals(to, cur)) return to;
            cur = to;
        }
        return cur;
    }

    /// <summary>Trimmed, blanks and no-ops dropped, one rule per name (the newest), loops dropped.</summary>
    internal static IReadOnlyList<GenreAlias> Normalize(IEnumerable<GenreAlias> aliases, bool mergeSpellings)
    {
        IEqualityComparer<string> comparer = mergeSpellings ? LooseComparer.Instance : StringComparer.OrdinalIgnoreCase;
        var list = new List<GenreAlias>();
        foreach (var a in aliases)
        {
            if (a == null) continue;
            var f = a.From?.Trim() ?? string.Empty;
            var t = a.To?.Trim() ?? string.Empty;
            if (f.Length == 0 || t.Length == 0 || string.Equals(f, t, StringComparison.Ordinal)) continue;
            list.RemoveAll(x => comparer.Equals(x.From, f));
            // A rule that would lead back to its own name (a hand-edited file) is dropped.
            if (!comparer.Equals(f, t) && comparer.Equals(Follow(list, t, comparer), f)) continue;
            list.Add(new GenreAlias(f, t));
        }
        return list;
    }

    private static bool SameRules(IReadOnlyList<GenreAlias> a, IReadOnlyList<GenreAlias> b)
    {
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
            if (!string.Equals(a[i].From, b[i].From, StringComparison.Ordinal) || !string.Equals(a[i].To, b[i].To, StringComparison.Ordinal))
                return false;
        return true;
    }

    private static bool SameSpellings(Dictionary<string, string> a, Dictionary<string, string> b)
    {
        if (a.Count != b.Count) return false;
        foreach (var (key, value) in b)
            if (!a.TryGetValue(key, out var other) || !string.Equals(other, value, StringComparison.Ordinal)) return false;
        return true;
    }

    /// <summary>A hyphen, a dash or a space: what <see cref="MergeSpellings"/> ignores.</summary>
    private static bool IsIgnorable(char c)
        => c < 128 ? c is '-' or ' ' or '\t' : c is '‐' or '‑' or '‒' or '–' or '—' || char.IsWhiteSpace(c);

    /// <summary>One configuration, swapped as a unit so a reader never mixes two.</summary>
    internal sealed class State
    {
        public static readonly State Empty = new(Array.Empty<GenreAlias>(), false, null, null);

        public readonly IReadOnlyList<GenreAlias> Aliases;
        public readonly bool MergeSpellings;
        public readonly IEqualityComparer<string> Comparer;
        public readonly Dictionary<string, string>? Spellings;
        /// <summary>The spellings the library holds (ignoring case), when they were counted.</summary>
        public readonly HashSet<string>? Observed;
        /// <summary>One spelling on but not picked yet: names compare ignoring hyphens and spaces.
        /// Once picked, every name met resolves to its pick, so ignoring case is enough.</summary>
        public readonly bool LooseSame;
        private readonly Dictionary<string, string>? _map;
        private readonly Dictionary<string, string>.AlternateLookup<ReadOnlySpan<char>> _mapLookup;
        // The rules then the spellings, folded into one table: one lookup a genre (the hot path).
        private readonly Dictionary<string, string>? _shown;
        private readonly Dictionary<string, string>.AlternateLookup<ReadOnlySpan<char>> _shownLookup;
        // Every spelling met → what it shows as, ignoring case only: the BCL's fast comparer on
        // the per-song path; the table above (hyphens and spaces ignored) only for a name not met.
        private readonly Dictionary<string, string>? _shownCi;
        private readonly Dictionary<string, string>.AlternateLookup<ReadOnlySpan<char>> _shownCiLookup;

        public bool IsEmpty => _map == null && !MergeSpellings;

        public State(IReadOnlyList<GenreAlias> aliases, bool mergeSpellings, Dictionary<string, string>? spellings,
            HashSet<string>? observed)
        {
            Aliases = aliases;
            MergeSpellings = mergeSpellings;
            Comparer = mergeSpellings ? LooseComparer.Instance : StringComparer.OrdinalIgnoreCase;
            Spellings = mergeSpellings ? spellings : null;
            Observed = mergeSpellings ? observed : null;
            LooseSame = mergeSpellings && Spellings == null;
            if (aliases.Count > 0)
            {
                // Each name straight to where its chain ends (A→B, B→C: A→C).
                _map = new Dictionary<string, string>(aliases.Count, Comparer);
                foreach (var a in aliases) _map[a.From] = Follow(aliases, a.From, Comparer);
                _mapLookup = _map.GetAlternateLookup<ReadOnlySpan<char>>();
            }
            if (_map == null && Spellings == null) return;
            _shown = new Dictionary<string, string>((Spellings?.Count ?? 0) + (_map?.Count ?? 0), Comparer);
            if (Spellings != null)
                foreach (var (key, spelled) in Spellings) _shown[key] = spelled;
            if (_map != null)
            {
                foreach (var (from, to) in _map)
                {
                    // A rule outranks the spelling of its own name; its end takes the spelling.
                    _shown.Remove(from);
                    _shown[from] = Spellings != null && Spellings.TryGetValue(to, out var spelled) ? spelled : to;
                }
            }
            _shownLookup = _shown.GetAlternateLookup<ReadOnlySpan<char>>();
            if (!mergeSpellings)
            {
                _shownCi = _shown;
            }
            else if (Observed != null)
            {
                _shownCi = new Dictionary<string, string>(Observed.Count, StringComparer.OrdinalIgnoreCase);
                foreach (var name in Observed)
                    if (_shownLookup.TryGetValue(name, out var shown)) _shownCi[name] = shown;
            }
            if (_shownCi != null) _shownCiLookup = _shownCi.GetAlternateLookup<ReadOnlySpan<char>>();
        }

        /// <summary>The rule's end for <paramref name="name"/>, or null.</summary>
        public string? ResolveAlias(ReadOnlySpan<char> name)
            => _map != null && _mapLookup.TryGetValue(name, out var to) ? to : null;

        /// <summary>What <paramref name="name"/> shows as, or null when it shows as itself.</summary>
        public string? Resolve(ReadOnlySpan<char> name)
        {
            if (_shownCi != null && _shownCiLookup.TryGetValue(name, out var known)) return known;
            if (!MergeSpellings || _shown == null) return null;
            return _shownLookup.TryGetValue(name, out var shown) ? shown : null;
        }

        /// <summary>One genre under this configuration's comparison (two shown names).</summary>
        public bool Same(ReadOnlySpan<char> a, ReadOnlySpan<char> b)
            => a.Equals(b, StringComparison.OrdinalIgnoreCase) || (LooseSame && LooseComparer.SpanEquals(a, b));
    }

    /// <summary>Case-insensitive, ignoring hyphens, dashes and spaces ("Hip-Hop" = "hip hop").
    /// Takes spans too, so a lookup never allocates.</summary>
    internal sealed class LooseComparer : IEqualityComparer<string>, IAlternateEqualityComparer<ReadOnlySpan<char>, string>
    {
        public static readonly LooseComparer Instance = new();

        public bool Equals(string? x, string? y) => x == null || y == null ? x == y : SpanEquals(x, y);

        public int GetHashCode(string obj) => SpanHash(obj);

        public bool Equals(ReadOnlySpan<char> alternate, string other) => SpanEquals(alternate, other);

        public int GetHashCode(ReadOnlySpan<char> alternate) => SpanHash(alternate);

        public string Create(ReadOnlySpan<char> alternate) => alternate.ToString();

        public static bool SpanEquals(ReadOnlySpan<char> a, ReadOnlySpan<char> b)
        {
            int i = 0, j = 0;
            while (true)
            {
                while (i < a.Length && IsIgnorable(a[i])) i++;
                while (j < b.Length && IsIgnorable(b[j])) j++;
                if (i == a.Length || j == b.Length) return i == a.Length && j == b.Length;
                if (a[i] != b[j] && char.ToUpperInvariant(a[i]) != char.ToUpperInvariant(b[j])) return false;
                i++;
                j++;
            }
        }

        // A plain multiply-xor over the folded letters (HashCode.Add a letter cost several times
        // more on the per-song path); ASCII letters fold without a call.
        private static int SpanHash(ReadOnlySpan<char> s)
        {
            var hash = 5381u;
            foreach (var c in s)
            {
                if (IsIgnorable(c)) continue;
                var u = c < 128 ? (c is >= 'a' and <= 'z' ? (char)(c - 32) : c) : char.ToUpperInvariant(c);
                hash = (hash * 33) ^ u;
            }
            return (int)(hash ^ (hash >> 15));
        }
    }
}

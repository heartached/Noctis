using System.ComponentModel;
using System.Globalization;
using System.Resources;

namespace Noctis.Localization;

/// <summary>
/// UI string lookup with live language switching. Strings live in <c>Localization/Strings.resx</c>
/// (English, the fallback) and one <c>Strings.{culture}.resx</c> per translation; the SDK
/// compiles them into satellite assemblies, so adding a language is adding a file — no code.
///
/// XAML binds through <see cref="TExtension"/> (<c>{loc:T Key}</c>) to the indexer here;
/// changing the culture raises one PropertyChanged for the indexer and every bound string
/// re-reads. Code uses <see cref="T"/>. Missing keys return the key itself so a typo is
/// visible in the UI instead of an empty label.
/// </summary>
public sealed class Loc : INotifyPropertyChanged
{
    public static Loc Instance { get; } = new();

    /// <summary>Setting value meaning "follow the OS language".</summary>
    public const string SystemLanguage = "";

    // A headless test host can supply a deterministic OS language. The desktop
    // and mobile apps keep using the installed UI culture.
    internal static CultureInfo? SystemCultureOverride { get; set; }
    private static CultureInfo SystemCulture => SystemCultureOverride ?? CultureInfo.InstalledUICulture;

    /// <summary>
    /// Cultures that ship a translation, English first — discovered from the satellite
    /// assemblies next to the app (<c>&lt;culture&gt;/Noctis.resources.dll</c>), so a translation
    /// merged from Crowdin (https://crowdin.com/project/noctis) appears in the Language picker
    /// with no code change. Cultures that only a language pack provides
    /// (<see cref="SetOverlays"/>) follow the shipped ones.
    /// </summary>
    public static IReadOnlyList<string> Supported
    {
        get
        {
            var shipped = _supported ??= DiscoverSupported();
            var extra = Instance._overlayCultures;
            if (extra.Count == 0) return shipped;
            return shipped.Concat(extra.Where(c => !shipped.Contains(c, StringComparer.OrdinalIgnoreCase))).ToList();
        }
    }
    private static IReadOnlyList<string>? _supported;

    /// <summary>
    /// Cultures compiled in as a fallback for hosts with no satellite directory to scan
    /// (Android embeds the satellite assemblies in the APK). Kept in sync with the
    /// Strings.*.resx files by LocalizationTests.KnownCultures_ListsEveryShippedTranslation.
    /// </summary>
    public static IReadOnlyList<string> KnownCultures { get; } =
        new[] { "ar", "de", "es", "fa", "fr", "ja", "ko", "nl", "ru", "tr", "zh-Hans", "zh-Hant" };

    private static IReadOnlyList<string> DiscoverSupported()
    {
        var found = new List<string> { "en" };
        var assembly = typeof(Loc).Assembly;
        var satelliteName = assembly.GetName().Name + ".resources.dll";
        try
        {
            var baseDir = AppContext.BaseDirectory;
            if (Directory.Exists(baseDir))
            {
                foreach (var dir in Directory.EnumerateDirectories(baseDir))
                {
                    if (!File.Exists(Path.Combine(dir, satelliteName))) continue;
                    var name = Path.GetFileName(dir);
                    try { _ = CultureInfo.GetCultureInfo(name); } catch (CultureNotFoundException) { continue; }
                    if (!found.Contains(name, StringComparer.OrdinalIgnoreCase)) found.Add(name);
                }
            }
        }
        catch (Exception) { /* unreadable install dir: fall through to the probe */ }

        if (found.Count == 1)
        {
            // No satellite folders on disk (Android): ask the runtime for each known
            // culture's satellite assembly instead. GetSatelliteAssembly throws when the
            // culture did not ship, so the list stays honest about what is loadable.
            foreach (var name in KnownCultures)
            {
                try
                {
                    assembly.GetSatelliteAssembly(CultureInfo.GetCultureInfo(name));
                    found.Add(name);
                }
                catch (Exception) { /* not shipped in this build */ }
            }
        }

        return found.Skip(1).OrderBy(c => CultureInfo.GetCultureInfo(c).NativeName, StringComparer.CurrentCultureIgnoreCase).Prepend("en").ToList();
    }

    private readonly ResourceManager _resources = new("Noctis.Localization.Strings", typeof(Loc).Assembly);
    // On the Gregorian calendar whatever the language's default (Persian counts years from 621):
    // a library's dates are Gregorian (Helpers/GregorianCulture).
    private CultureInfo _culture = Noctis.Helpers.GregorianCulture.For(CultureInfo.CurrentUICulture);

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Raised after the culture changes, for code that caches strings (sidebar labels).</summary>
    public event EventHandler? CultureChanged;

    /// <summary>The culture strings are currently served in, on the Gregorian calendar.</summary>
    public CultureInfo Culture => _culture;

    /// <summary>Indexer for XAML bindings: <c>Instance["Nav.Home"]</c>.</summary>
    public string this[string key]
    {
        get
        {
            if (Interlocked.Increment(ref _indexerReads) % SweepEveryReads == 0 && !_sweeping)
                QueueSweep();
            return Get(key);
        }
    }

    /// <summary>
    /// Every <c>{loc:T}</c> binding reads the indexer once when it starts; after this many reads
    /// a sweep runs (<see cref="QueueSweep"/>). Internal for tests.
    /// </summary>
    internal const int SweepEveryReads = 2048;

    /// <summary>Property name of the sweep notification: no binding reads a property of that name.</summary>
    internal const string SweepPropertyName = "Sweep";

    private int _indexerReads;
    private Avalonia.Threading.Dispatcher? _sweepQueuedOn;
    private bool _sweeping;

    /// <summary>
    /// Each <c>{loc:T}</c> binding is a weak PropertyChanged subscription here, and Avalonia drops
    /// the subscription of a control that is gone only while this object raises PropertyChanged,
    /// which it otherwise does only on a language change. So every discarded localized control
    /// (a page, dialog, menu or row built and thrown away) kept a WeakReference, its GC handle
    /// and a dictionary slot for the whole session: 38 per song change on the Home page, 12,160
    /// after 320 songs (memory harness, 11-14), in a list that only grows. A notification for a
    /// property nobody binds lets Avalonia sweep them; the bindings themselves ignore it.
    /// </summary>
    private void QueueSweep()
    {
        // One sweep waits at a time, held by the dispatcher it was posted to. A dispatcher that is
        // replaced drops its queued jobs (the headless test session starts every test on a new
        // one): a plain flag stayed set by a sweep that never ran, and no sweep ran again for the
        // rest of the session (207,847 slots late in a full test run, 12-13).
        var dispatcher = Avalonia.Threading.Dispatcher.UIThread;
        if (ReferenceEquals(Interlocked.Exchange(ref _sweepQueuedOn, dispatcher), dispatcher)) return;
        dispatcher.Post(() =>
        {
            Interlocked.CompareExchange(ref _sweepQueuedOn, null, dispatcher);
            _sweeping = true;
            try { PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(SweepPropertyName)); }
            finally { _sweeping = false; }
        }, Avalonia.Threading.DispatcherPriority.Background);
    }

    /// <summary>The string for <paramref name="key"/> in the current culture (English fallback, key on miss).</summary>
    public static string T(string key) => Instance.Get(key);

    /// <summary><see cref="T"/> with <see cref="string.Format(IFormatProvider, string, object[])"/> in the current culture.</summary>
    public static string T(string key, params object[] args)
        => string.Format(Instance._culture, Instance.Get(key), args);

    /// <summary>
    /// A count in words ("1 song", "5 песен"). The key's value holds the language's plural forms
    /// separated by '|', in CLDR order: English, Dutch, Spanish, French, Turkish, Persian one|other; Russian
    /// one|few|many (1 песня, 2 песни, 5 песен); Arabic zero|one|two|few|many|other; Japanese,
    /// Korean and Chinese a single form. {0} is the count; <paramref name="args"/> are {1} on.
    /// A value with fewer forms than its language has uses its last one.
    /// </summary>
    public static string Plural(string key, long count, params object[] args)
    {
        var forms = Instance.Get(key).Split('|');
        var form = forms[Math.Min(PluralForm(PluralLanguage(), count), forms.Length - 1)];
        var values = new object[args.Length + 1];
        // The count with the language's digit grouping ("14,208", "14 208"), whether the form
        // writes {0} or {0:N0}: the phone's forms wrote {0}, which printed "14208 scrobbles".
        values[0] = count.ToString("N0", Instance._culture);
        args.CopyTo(values, 1);
        return string.Format(Instance._culture, form, values);
    }

    /// <summary>The language whose plural rules apply: the translation the strings come from
    /// (an Italian phone reads the English fallback, so English rules).</summary>
    private static string PluralLanguage()
    {
        try { return CultureInfo.GetCultureInfo(Resolve(Instance._culture.Name)).TwoLetterISOLanguageName; }
        catch (CultureNotFoundException) { return "en"; }
    }

    /// <summary>The index of the CLDR plural form <paramref name="n"/> takes in <paramref name="language"/>
    /// (integers only; the order the '|'-separated forms are written in).</summary>
    public static int PluralForm(string language, long n)
    {
        n = Math.Abs(n);
        long mod10 = n % 10, mod100 = n % 100;
        switch (language)
        {
            case "ja" or "ko" or "zh" or "vi" or "th" or "id" or "ms":
                return 0;
            case "ru" or "uk" or "be":
                if (mod10 == 1 && mod100 != 11) return 0;
                if (mod10 is >= 2 and <= 4 && mod100 is < 12 or > 14) return 1;
                return 2;
            case "pl":
                if (n == 1) return 0;
                if (mod10 is >= 2 and <= 4 && mod100 is < 12 or > 14) return 1;
                return 2;
            case "ar":
                if (n == 0) return 0;
                if (n == 1) return 1;
                if (n == 2) return 2;
                if (mod100 is >= 3 and <= 10) return 3;
                if (mod100 is >= 11 and <= 99) return 4;
                return 5;
            case "fr" or "pt" or "fa":
                return n <= 1 ? 0 : 1;
            default:
                return n == 1 ? 0 : 1;
        }
    }

    /// <summary>"Español (Spanish)", "中文（简体） (Chinese, Simplified)"; just "English" when both names agree.
    /// How the Language pickers (desktop and phone) name a shipped translation.</summary>
    public static string DescribeCulture(string code)
    {
        var culture = CultureInfo.GetCultureInfo(code);
        var native = char.ToUpperInvariant(culture.NativeName[0]) + culture.NativeName[1..];
        var english = culture.EnglishName.Replace(" (", ", ").TrimEnd(')');
        return string.Equals(native, english, StringComparison.OrdinalIgnoreCase) ? native : $"{native} ({english})";
    }

    private string Get(string key)
    {
        // Language-pack strings win over the compiled ones, walking the culture chain the way
        // ResourceManager does (en-XA → en); a key a pack lacks falls through to the resx,
        // which ends at English.
        var overlays = _overlays;
        if (overlays.Count > 0)
            for (var c = _culture; !c.Equals(CultureInfo.InvariantCulture); c = c.Parent)
                if (overlays.TryGetValue(c.Name, out var strings) && strings.TryGetValue(key, out var value))
                    return value;
        try { return _resources.GetString(key, _culture) ?? key; }
        catch (MissingManifestResourceException) { return key; }
    }

    private IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> _overlays =
        new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<string> _overlayCultures = Array.Empty<string>();

    /// <summary>Raised after <see cref="SetOverlays"/> changed the set of language-pack cultures or strings.</summary>
    public event EventHandler? OverlaysChanged;

    /// <summary>
    /// <paramref name="key"/>, or on macOS its <c>key + "Mac"</c> wording ("menu bar" for "tray",
    /// "Trash" for "Recycle Bin") when the app has one. A language that has not translated the
    /// macOS wording keeps its own text for <paramref name="key"/> instead of falling back to English.
    /// </summary>
    public static string Platform(string key) => Platform(key, OperatingSystem.IsMacOS());

    /// <summary><see cref="Platform(string)"/> with the platform given. Internal for tests.</summary>
    internal static string Platform(string key, bool isMac)
    {
        if (!isMac) return T(key);
        var macKey = key + "Mac";
        var englishMac = English(macKey);
        if (englishMac is null) return T(key);
        var mac = T(macKey);
        var text = T(key);
        return mac == englishMac && text != English(key) ? text : mac;
    }

    /// <summary>The English (neutral) string for <paramref name="key"/>, or null when the app has no such key.</summary>
    public static string? English(string key)
    {
        try { return Instance._resources.GetString(key, CultureInfo.InvariantCulture); }
        catch (MissingManifestResourceException) { return null; }
    }

    /// <summary>
    /// Replaces the language-pack layer: culture name → (key → text). Only keys the app knows
    /// should be passed (the pack loader filters them). Bound strings re-read when the change
    /// touches the current culture; <see cref="Supported"/> then lists the pack cultures too.
    /// </summary>
    public void SetOverlays(IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>? overlays)
    {
        var next = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (culture, strings) in overlays ?? new Dictionary<string, IReadOnlyDictionary<string, string>>())
            if (strings.Count > 0) next[culture] = strings;

        var touchesCurrent = false;
        for (var c = _culture; !c.Equals(CultureInfo.InvariantCulture); c = c.Parent)
        {
            _overlays.TryGetValue(c.Name, out var before);
            next.TryGetValue(c.Name, out var after);
            if (!ReferenceEquals(before, after)) touchesCurrent = true;
        }

        _overlays = next;
        _overlayCultures = next.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();
        // Only a change to what is on screen re-reads the bindings: this can run while the
        // pack host loads, and nothing needs a refresh for a culture nobody is using.
        if (touchesCurrent) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item"));
        OverlaysChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Switches the UI language. <paramref name="languageCode"/> is a culture name ("es",
    /// "pt-BR") or <see cref="SystemLanguage"/> to follow the OS. Unknown names fall back to
    /// the OS culture. Every <c>{loc:T}</c> binding re-reads; <see cref="CultureChanged"/> fires.
    /// </summary>
    public void SetCulture(string? languageCode)
    {
        CultureInfo culture;
        if (string.IsNullOrWhiteSpace(languageCode))
        {
            culture = SystemCulture;
        }
        else
        {
            try { culture = CultureInfo.GetCultureInfo(languageCode.Trim()); }
            catch (CultureNotFoundException) { culture = SystemCulture; }
        }

        if (culture.Name == _culture.Name) return;
        _culture = Noctis.Helpers.GregorianCulture.For(culture);
        // "Item" is the CLR name of the indexer; Avalonia's indexer node re-reads only on that
        // (or an empty name), not on the WPF-style "Item[]".
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item"));
        CultureChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// The language a stored setting resolves to: the setting itself when it names a shipped
    /// translation, else the OS language's parent if that ships, else English. Used by the
    /// Settings picker to show which entry is active.
    /// </summary>
    public static string Resolve(string? setting)
    {
        var name = string.IsNullOrWhiteSpace(setting) ? SystemCulture.Name : setting.Trim();
        CultureInfo culture;
        try { culture = CultureInfo.GetCultureInfo(name); }
        catch (CultureNotFoundException) { return Supported[0]; }
        // Walk the parent chain the way ResourceManager does: zh-CN → zh-Hans → zh, es-MX → es.
        for (var c = culture; !c.Equals(CultureInfo.InvariantCulture); c = c.Parent)
        {
            var match = Supported.FirstOrDefault(s => c.Name.Equals(s, StringComparison.OrdinalIgnoreCase));
            if (match is not null) return match;
        }
        return Supported[0];
    }
}

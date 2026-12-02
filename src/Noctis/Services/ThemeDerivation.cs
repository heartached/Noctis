using Avalonia.Media;

namespace Noctis.Services;

public static class ThemeDerivation
{
    public static double RelativeLuminance(Color c)
    {
        static double Channel(byte v)
        {
            var s = v / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);
    }

    public static double ContrastRatio(Color a, Color b)
    {
        var la = RelativeLuminance(a);
        var lb = RelativeLuminance(b);
        var lighter = Math.Max(la, lb);
        var darker = Math.Min(la, lb);
        return (lighter + 0.05) / (darker + 0.05);
    }

    internal static Color ParseHex(string hex, Color fallback)
    {
        try { return Color.Parse(hex.Trim()); }
        catch { return fallback; }
    }

    /// <summary>
    /// Returns a foreground color that meets the WCAG contrast target against <paramref name="bg"/>.
    /// Picks the white-or-black pole that already has more contrast, then darkens/lightens until
    /// the target is met. Always converges (black-on-white = 21:1 covers any target ≤ 21).
    /// </summary>
    public static Color PickReadableText(Color bg, double minRatio)
    {
        var startWhite = ContrastRatio(bg, Colors.White) >= ContrastRatio(bg, Colors.Black);
        var fg = startWhite ? Colors.White : Colors.Black;

        if (ContrastRatio(bg, fg) >= minRatio) return fg;

        // Move 16 steps toward the opposite pole; one of them must satisfy.
        for (var i = 1; i <= 16; i++)
        {
            var t = i / 16.0;
            var candidate = startWhite
                ? Mix(Colors.White, Colors.Black, t)
                : Mix(Colors.Black, Colors.White, t);
            if (ContrastRatio(bg, candidate) >= minRatio) return candidate;
        }
        return startWhite ? Colors.White : Colors.Black;
    }

    internal static Color Mix(Color a, Color b, double t)
    {
        t = Math.Clamp(t, 0, 1);
        byte r = (byte)(a.R + (b.R - a.R) * t);
        byte g = (byte)(a.G + (b.G - a.G) * t);
        byte bl = (byte)(a.B + (b.B - a.B) * t);
        return Color.FromRgb(r, g, bl);
    }

    internal static Color WithAlpha(Color c, byte a) => Color.FromArgb(a, c.R, c.G, c.B);

    /// <summary>The page and second colour a custom theme starts from, per base mode (the
    /// theme editor's Dark / Light pills, and the fall-back for a hex that does not parse).</summary>
    public const string DarkMainDefault = "#121212", DarkSidebarDefault = "#1C1C1C";
    public const string LightMainDefault = "#F5F5F5", LightSidebarDefault = "#EAEAEA";

    /// <summary>True when a surface of this colour takes light text: white contrasts with it
    /// at least as well as black (the pole <see cref="PickReadableText"/> starts from).</summary>
    public static bool IsDarkSurface(Color bg) => ContrastRatio(bg, Colors.White) >= ContrastRatio(bg, Colors.Black);

    /// <summary>What the variant's text colour must reach on the sidebar colour (WCAG AAA).</summary>
    internal const double SidebarTextContrast = 7.0;

    /// <summary>A control whose only cue is a fill (an off toggle's track) must clear this.</summary>
    internal const double ControlCueContrast = 1.3;

    /// <summary>Source-over composite of <paramref name="top"/> on an opaque <paramref name="under"/>.</summary>
    internal static Color Over(Color top, Color under)
    {
        var a = top.A / 255.0;
        return Color.FromRgb(
            (byte)Math.Round(top.R * a + under.R * (1 - a)),
            (byte)Math.Round(top.G * a + under.G * (1 - a)),
            (byte)Math.Round(top.B * a + under.B * (1 - a)));
    }

    /// <summary>
    /// The colour <paramref name="share"/> of the way from the first surface to
    /// <paramref name="pole"/> (a dimmer text tier), moved further toward the pole until it clears
    /// <paramref name="minRatio"/> on every surface; the pole itself when nothing short of it does.
    /// </summary>
    internal static Color TextToward(Color pole, double share, double minRatio, params Color[] surfaces) =>
        TextToward(pole, share, minRatio, out _, surfaces);

    /// <summary><see cref="TextToward(Color, double, double, Color[])"/>, also giving the share it
    /// ended on, so a brighter tier can start from there and never come out dimmer.</summary>
    internal static Color TextToward(Color pole, double share, double minRatio, out double endShare, params Color[] surfaces)
    {
        for (var s = share; s < 1.0; s += 1.0 / 64)
        {
            var c = Mix(surfaces[0], pole, s);
            if (surfaces.All(bg => ContrastRatio(c, bg) >= minRatio)) { endShare = s; return c; }
        }
        endShare = 1.0;
        return Color.FromRgb(pole.R, pole.G, pole.B);
    }

    /// <summary>
    /// The accent overlay (Helpers.AccentPalette) picks the accent text, the selection outline and
    /// the accent-pill outline against the built-in pages (#252525 / white). A custom or pack
    /// theme's page can be anything: Crimson text on a #808080 page read at 1.03:1, Navy text on
    /// a #444444 page at 2.9:1, a Lemon pill vanished on a cream page. Re-picks those keys of
    /// <paramref name="accentOverlay"/> against the theme's own page and card surfaces:
    /// unchanged where they already read, otherwise moved toward the text polarity until they do.
    /// </summary>
    public static void FitAccentToPage(Avalonia.Controls.ResourceDictionary accentOverlay,
        Avalonia.Controls.IResourceDictionary theme, bool isLight)
    {
        if (!theme.TryGetValue("AppMainBackgroundColor", out var m) || m is not Color pageRaw) return;
        if (!accentOverlay.TryGetValue("SystemAccentColor", out var a) || a is not Color accent) return;
        var pole = isLight ? Colors.Black : Colors.White;
        var page = Color.FromRgb(pageRaw.R, pageRaw.G, pageRaw.B);
        var card = theme.TryGetValue("SystemControlBackgroundBaseLowBrush", out var b) && b is ISolidColorBrush cb
            ? Over(cb.Color, page) : page;

        Color Fit(Color c, double min)
        {
            for (var i = 0; i <= 32; i++)
            {
                var candidate = Mix(c, pole, i / 32.0);
                if (ContrastRatio(candidate, page) >= min && ContrastRatio(candidate, card) >= min) return candidate;
            }
            return pole;
        }

        if (accentOverlay.TryGetValue("AccentTextBrush", out var t) && t is ISolidColorBrush text)
            accentOverlay["AccentTextBrush"] = new SolidColorBrush(Fit(text.Color, 3.0));
        if (accentOverlay.TryGetValue("AccentTextExactBrush", out var e) && e is ISolidColorBrush exactBrush)
        {
            var exact = Fit(exactBrush.Color, 3.0);
            accentOverlay["AccentTextExactBrush"] = new SolidColorBrush(exact);
            // The selection outline is the exact accent text colour at 0.9 (AccentPalette).
            accentOverlay["SelectionStrokeBrush"] = new SolidColorBrush(exact, 0.9);
            // An accent fill that melts into the page gets the same visible edge.
            if (Math.Min(ContrastRatio(accent, page), ContrastRatio(accent, card)) < AccentEdgeContrast)
                accentOverlay["AccentBorderBrush"] = new SolidColorBrush(exact);
        }
    }

    /// <summary>Under this ratio against the page (or a card) an accent-filled pill gets an outline.</summary>
    internal const double AccentEdgeContrast = 1.5;

    /// <summary>
    /// Expands a CustomThemeDefinition into the full ResourceDictionary the app expects.
    /// Caller merges this onto Application.Resources; App.SetAccent runs after to overlay
    /// the active accent palette (Dark1/2/3, Light1/2/3, etc.).
    /// </summary>
    public static IDictionary<string, object> Derive(Noctis.Models.CustomThemeDefinition def)
    {
        var storedDark = !string.Equals(def.BaseMode, "Light", StringComparison.OrdinalIgnoreCase);
        var main = ParseHex(def.MainBackgroundHex, Color.Parse(storedDark ? DarkMainDefault : LightMainDefault));
        // The base variant belongs to the page, not to the stored BaseMode: Fluent's own text
        // follows the variant, so a Light base on a dark page is black text on black. The
        // editor's Light pill saved exactly that until 12-01 (it left the dark colours in place).
        var isDark = IsDarkSurface(main);
        var sidebar = ParseHex(def.SidebarBackgroundHex, Color.Parse(isDark ? DarkSidebarDefault : LightSidebarDefault));
        var accent = ParseHex(def.AccentHex, Color.Parse("#E74856"));

        // Foregrounds clamped against the main background.
        var primary    = PickReadableText(main, 4.5);
        var secondary  = PickReadableText(main, 3.0);
        var tertiary   = PickReadableText(main, 2.0);

        // Opaque island base = main bg; we encode the 0xF0 alpha later.
        var islandBase = main;
        var islandFg          = PickReadableText(islandBase, 4.5);
        var islandFgSecondary = PickReadableText(islandBase, 3.0);
        var islandFgTertiary  = PickReadableText(islandBase, 2.0);

        // Surface ramp — alpha overlays of the foreground polarity, matching Dark.axaml steps.
        var overlayColor = isDark ? Colors.White : Colors.Black;
        var stripe        = WithAlpha(overlayColor, 0x08);
        var hover         = WithAlpha(overlayColor, 0x14);
        var homePill      = WithAlpha(overlayColor, 0x14);
        var homePillHover = WithAlpha(overlayColor, 0x26);
        var sidebarHover  = WithAlpha(overlayColor, 0x14);

        // The sidebar colour paints every menu, submenu and tooltip, the folder pane, the lyrics
        // panel's base and the Home / Settings cards (AppSidebarBackground and
        // SystemControlBackgroundBaseLowBrush), all of them under the variant's text colour. A
        // sidebar far from the page (a near-white one on a dark theme) left that text at ~1.1:1,
        // so it keeps its hue but is darkened (lightened on a light theme) until the text
        // polarity clears AAA on it, which leaves room for the dimmer text tiers below.
        var sidebarSafe = sidebar;
        var sidebarAway = isDark ? Colors.Black : Colors.White;
        for (var i = 1; i <= 32 && ContrastRatio(overlayColor, sidebarSafe) < SidebarTextContrast; i++)
            sidebarSafe = WithAlpha(Mix(sidebar, sidebarAway, i / 32.0), sidebar.A);

        // Sidebar selected = lift the sidebar background a notch toward foreground polarity.
        var sidebarSelected     = Mix(sidebarSafe, overlayColor, 0.08);
        var sidebarSelectedHov  = Mix(sidebarSafe, overlayColor, 0.14);

        // Fluent's own text tiers (most text in the app: SystemControlForegroundBase*Brush) are
        // alpha overlays of the variant's polarity tuned for Gray / white; on a mid grey or a
        // tinted card they fell under the floor. The same 80 / 60 / 40 % steps, made opaque on
        // the page and pushed toward the polarity until they clear every surface text sits on:
        // the page, the sidebar colour, a Home card and a pill field on a card.
        var sidebarOpaque = Over(sidebarSafe, main);
        Color[] textSurfaces =
        {
            main, sidebarOpaque,
            Over(WithAlpha(overlayColor, 0x14), main),
            Over(WithAlpha(overlayColor, 0x1C), sidebarOpaque),
        };
        var textHigh       = overlayColor;
        var textMediumLow  = TextToward(overlayColor, 0.4, 3.0, out var lowShare, textSurfaces);
        var textMedium     = TextToward(overlayColor, Math.Max(0.6, lowShare), 4.5, out var mediumShare, textSurfaces);
        var textMediumHigh = TextToward(overlayColor, Math.Max(0.8, mediumShare), 4.5, textSurfaces);
        // The menu card's secondary text and icons, the same way on the sidebar colour.
        var menuSecondary  = TextToward(overlayColor, 0.55, 4.5, sidebarOpaque, textSurfaces[3]);
        var menuIcon       = TextToward(overlayColor, isDark ? 0.65 : 0.6, 3.0, sidebarOpaque, textSurfaces[3]);

        // Opaque surfaces the base dictionaries carry as fixed greys tuned for Gray (#1C1C1C
        // queue drawer, #2E2E2E artwork placeholder, on Light too): a dark slab on a light page,
        // a grey patch on a tinted one. Taken from the page the way Ink / Smoke take theirs.
        var queueDrawer   = Mix(main, overlayColor, 0.04);
        var queueDrawerFg = PickReadableText(queueDrawer, 4.5);
        var placeholder   = Mix(main, overlayColor, 0.10);

        var dict = new Dictionary<string, object>
        {
            // ── Sentinel read by App.SetTheme ──
            ["__BaseVariant"] = isDark ? "Dark" : "Light",

            // ── Accent (a stub; App.SetAccent overlays the real palette right after) ──
            ["SystemAccentColor"] = accent,
            ["AccentColorBrush"]  = new SolidColorBrush(accent),
            ["AccentButtonBackground"] = new SolidColorBrush(accent),
            ["AccentForegroundBrush"] = new SolidColorBrush(Colors.White),
            ["SystemControlHighlightAccentBrush"]  = new SolidColorBrush(accent),
            ["SystemControlHighlightAccentBrush2"] = new SolidColorBrush(accent),
            ["ToggleSwitchFillOn"]            = new SolidColorBrush(accent),
            ["ToggleSwitchFillOnPointerOver"] = new SolidColorBrush(accent),
            ["ToggleSwitchFillOnPressed"]     = new SolidColorBrush(accent),
            ["ToggleSwitchFillOnDragging"]    = new SolidColorBrush(accent),

            // ── App backgrounds ──
            // The window root too, or the theme editor's "Main background" pick leaves the
            // base Gray #252525 framing the page (Discord, Mistery 09-21).
            ["AppWindowBackgroundBrush"] = new SolidColorBrush(main),
            ["AppSidebarBackground"]   = new SolidColorBrush(sidebarSafe),
            ["AppMainBackground"]      = new SolidColorBrush(main),
            ["AppMainBackgroundColor"] = main,
            ["TrackListStripeBrush"]   = new SolidColorBrush(stripe),
            ["TrackListHoverBrush"]    = new SolidColorBrush(hover),

            // ── Primary/secondary/tertiary text (extra keys used by views; safe additions) ──
            ["PrimaryTextBrush"]   = new SolidColorBrush(primary),
            ["SecondaryTextBrush"] = new SolidColorBrush(secondary),
            ["TertiaryTextBrush"]  = new SolidColorBrush(tertiary),

            // ── Fluent's text tiers (the variant's own keys; see Ink.axaml) ──
            ["SystemControlForegroundBaseHighBrush"]       = new SolidColorBrush(textHigh),
            ["SystemControlForegroundBaseMediumHighBrush"] = new SolidColorBrush(textMediumHigh),
            ["SystemControlForegroundBaseMediumBrush"]     = new SolidColorBrush(textMedium),
            ["SystemControlForegroundBaseMediumLowBrush"]  = new SolidColorBrush(textMediumLow),
            ["SystemBaseHighColor"]       = textHigh,
            ["SystemBaseMediumHighColor"] = textMediumHigh,
            ["SystemBaseMediumColor"]     = textMedium,
            ["SystemBaseMediumLowColor"]  = textMediumLow,
            ["MenuV2SecondaryBrush"]      = new SolidColorBrush(menuSecondary),
            ["MenuV2IconBrush"]           = new SolidColorBrush(menuIcon),

            // ── Surfaces and control cues the base dictionaries tune for Gray only ──
            ["QueueDrawerBackground"]        = new SolidColorBrush(queueDrawer),
            ["QueueDrawerForeground"]        = new SolidColorBrush(queueDrawerFg),
            ["ArtworkPlaceholderBackground"] = new SolidColorBrush(placeholder),
            // Text-coloured 1.5px outline (Ink's look); the base white vanished on a light page.
            ["InputOutlineBrush"]            = new SolidColorBrush(primary),
            // Multi-select wash: the base white one is invisible on a light page.
            ["TrackListMultiSelectBrush"]    = new SolidColorBrush(WithAlpha(overlayColor, isDark ? (byte)0x3F : (byte)0x26)),

            // ── Home cards ──
            ["HomeCardBackground"]      = new SolidColorBrush(homePill),
            ["HomeCardHoverBackground"] = new SolidColorBrush(homePillHover),

            // ── Sidebar highlight ──
            ["SidebarSelectedBrush"]      = new SolidColorBrush(sidebarSelected),
            ["SidebarSelectedHoverBrush"] = new SolidColorBrush(sidebarSelectedHov),
            ["SidebarHoverBrush"]         = new SolidColorBrush(sidebarHover),

            // ── Playback Island ──
            ["IslandBackground"]           = new SolidColorBrush(WithAlpha(islandBase, 0xF0)),
            // The pill itself paints this Color (PlaybackBarView's fill + Liquid Glass tint,
            // idle island); without it the base #202020 grey stayed on a teal theme (Discord,
            // Mistery 2026-10-10).
            ["IslandBackgroundColor"]      = islandBase,
            ["IslandForeground"]          = new SolidColorBrush(islandFg),
            ["IslandForegroundSecondary"]  = new SolidColorBrush(islandFgSecondary),
            ["IslandForegroundTertiary"]   = new SolidColorBrush(islandFgTertiary),
            ["IslandIconFill"]             = new SolidColorBrush(islandFg),
            ["IslandSliderFilled"]         = new SolidColorBrush(islandFg),
            ["IslandSliderUnfilled"]       = new SolidColorBrush(Mix(islandBase, overlayColor, 0.22)),
            ["IslandAlbumArtPlaceholder"]  = new SolidColorBrush(WithAlpha(overlayColor, 0x33)),
            ["IslandExplicitBadge"]        = new SolidColorBrush(WithAlpha(overlayColor, 0x88)),
            ["IslandTrackBoxSliderUnfilled"] = new SolidColorBrush(WithAlpha(overlayColor, 0x2E)),
            // Outline ring + Track Box fill: white on a dark pill (the built-in look), dark on
            // a light one, where white vanished.
            ["IslandOutlineBrush"]         = new SolidColorBrush(WithAlpha(overlayColor, 0x40)),
            ["IslandTrackBoxColor"]        = overlayColor,
            ["IslandIconAccent"]           = new SolidColorBrush(accent),
        };

        // System chrome keys all resolve to the main background (matches the built-in pattern).
        string[] chromeColorKeys =
        {
            "SystemChromeMediumColor", "SystemChromeMediumLowColor", "SystemChromeLowColor",
            "SystemChromeHighColor", "SystemAltHighColor", "SystemAltMediumColor",
            "SystemAltMediumHighColor", "SystemAltMediumLowColor", "SystemAltLowColor",
            "SystemRegionColor", "RegionColor",
        };
        foreach (var k in chromeColorKeys) dict[k] = main;

        string[] chromeBrushKeys =
        {
            "SystemControlBackgroundAltHighBrush", "SystemControlBackgroundAltMediumBrush",
            "SystemControlBackgroundAltMediumHighBrush", "SystemControlBackgroundAltMediumLowBrush",
            "SystemControlBackgroundBaseLowBrush", "SystemControlBackgroundBaseMediumBrush",
            "SystemControlBackgroundChromeMediumBrush", "SystemControlBackgroundChromeMediumLowBrush",
            "SystemControlBackgroundChromeWhiteBrush",
            "SystemControlPageBackgroundAltHighBrush", "SystemControlPageBackgroundBaseLowBrush",
            "SystemControlPageBackgroundBaseMediumBrush", "SystemControlPageBackgroundChromeLowBrush",
            "SystemControlPageBackgroundChromeMediumLowBrush",
            "SystemChromeMediumBrush", "SystemChromeMediumLowBrush", "SystemChromeLowBrush",
            "SystemChromeHighBrush", "SystemAltHighBrush", "SystemAltMediumBrush",
            "SystemAltMediumHighBrush", "SystemAltMediumLowBrush", "SystemAltLowBrush",
        };
        // BaseLow gets the sidebar tint (matches Midnight pattern for popups/menus that
        // need to differ slightly from the main page).
        foreach (var k in chromeBrushKeys)
            dict[k] = new SolidColorBrush(k == "SystemControlBackgroundBaseLowBrush" ? sidebarSafe : main);

        // An off toggle is only its track: the base #484C54 (both base dictionaries) melts into a
        // mid-grey card (a light sidebar colour darkened above), so it moves toward the text
        // polarity until it shows again; where it already shows the base value stays.
        var baseTrack = Color.Parse("#484C54");
        if (ContrastRatio(baseTrack, main) < ControlCueContrast || ContrastRatio(baseTrack, sidebarOpaque) < ControlCueContrast)
        {
            var track = overlayColor;
            for (var i = 1; i <= 32; i++)
            {
                var c = Mix(baseTrack, overlayColor, i / 32.0);
                if (ContrastRatio(c, main) >= ControlCueContrast && ContrastRatio(c, sidebarOpaque) >= ControlCueContrast) { track = c; break; }
            }
            dict["ToggleTrackOffBrush"] = new SolidColorBrush(track);
        }

        return dict;
    }
}

using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Noctis.Models;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-01c themes batch: colours that views and controls draw themselves (literals in their
/// XAML, or the theme key they name) must stay readable on every theme, not only on the Gray
/// theme they were tuned on. Each case reads the colour straight from the view's source (a
/// style setter or an element attribute), resolves it the way the running app does under
/// each built-in theme plus a light and a dark custom theme (a DynamicResource through the
/// real App.SetTheme; a literal as is), lays it over the surface the element sits on and
/// checks the contrast: text against 4.5:1 (3:1 for secondary / large text), a fill or a
/// cue against 1.1:1 (visibly there at all; a white wash on the white Light page is 1.0).
/// </summary>
public class ViewThemeVisibilityTests
{
    private static Noctis.App? s_app;

    private static readonly CustomThemeDefinition PaperLight = new()
    {
        Id = "paperlight", Name = "Paper Light", BaseMode = "Light",
        MainBackgroundHex = "#F4EFE6", SidebarBackgroundHex = "#EAE3D6", AccentHex = "#136F8C",
    };

    private static readonly CustomThemeDefinition GoldDark = new()
    {
        Id = "golddark", Name = "Gold Dark", BaseMode = "Dark",
        MainBackgroundHex = "#1A1410", SidebarBackgroundHex = "#231B15", AccentHex = "#F4D24B",
    };

    internal static readonly string[] Themes =
    {
        Noctis.App.ThemeGray, Noctis.App.ThemeDark, Noctis.App.ThemeMidnight, Noctis.App.ThemeLight,
        Noctis.App.ThemeInk, Noctis.App.ThemeSmoke, "Custom:" + PaperLight.Id, "Custom:" + GoldDark.Id,
    };

    private static Noctis.App RealApp()
    {
        if (s_app == null)
        {
            var app = new Noctis.App();
            app.Initialize();
            app.CustomThemeResolver = id => id == PaperLight.Id ? PaperLight : id == GoldDark.Id ? GoldDark : null;
            s_app = app;
        }
        return s_app;
    }

    /// <summary>The checkout the view sources are read from; NOCTIS_VIEWS_SRC_ROOT points the
    /// cases at another tree (an export of an older commit, to show what they caught).</summary>
    private static string RepoRoot([CallerFilePath] string here = "") =>
        Environment.GetEnvironmentVariable("NOCTIS_VIEWS_SRC_ROOT") is { Length: > 0 } root
            ? root
            : Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", ".."));

    /// <summary>
    /// The raw value a view's source gives <paramref name="property"/>: for an anchor
    /// <c>Selector="…"</c> the Setter of that style; otherwise the attribute on the element
    /// whose opening tag holds the anchor text (the anchor must occur once in the file, or
    /// end in "@n" to take its n-th occurrence).
    /// </summary>
    internal static string ReadValue(string file, string anchor, string property)
    {
        var text = File.ReadAllText(Path.Combine(RepoRoot(), file));
        var nth = 1;
        var suffix = Regex.Match(anchor, @"@(\d)$");
        if (suffix.Success)
        {
            nth = int.Parse(suffix.Groups[1].Value);
            anchor = anchor[..^2];
        }
        var at = -1;
        for (var i = 0; i < nth; i++)
        {
            at = text.IndexOf(anchor, at + 1, StringComparison.Ordinal);
            Assert.True(at >= 0, $"{file}: anchor not found: {anchor} ({i + 1})");
        }
        if (!suffix.Success)
            Assert.True(text.IndexOf(anchor, at + 1, StringComparison.Ordinal) < 0, $"{file}: anchor not unique: {anchor}");
        if (anchor.StartsWith("Selector=", StringComparison.Ordinal))
        {
            var end = text.IndexOf("</Style>", at, StringComparison.Ordinal);
            var body = text[at..end];
            var m = Regex.Match(body, $"<Setter Property=\"{Regex.Escape(property)}\" Value=\"([^\"]*)\"");
            Assert.True(m.Success, $"{file}: no {property} setter in {anchor}");
            return m.Groups[1].Value;
        }
        var open = text.LastIndexOf('<', at);
        var close = text.IndexOf('>', at);
        var tag = text[open..close];
        var a = Regex.Match(tag, $"\\s{Regex.Escape(property)}=\"([^\"]*)\"");
        Assert.True(a.Success, $"{file}: no {property} on the element of {anchor}");
        return a.Groups[1].Value;
    }

    private static Color Resolve(Noctis.App app, string value)
    {
        var res = Regex.Match(value, @"^\{DynamicResource (\w+)\}$");
        if (res.Success)
        {
            Assert.True(app.TryGetResource(res.Groups[1].Value, app.ActualThemeVariant, out var v),
                $"resource {res.Groups[1].Value} missing on {app.ActualThemeVariant}");
            return v switch
            {
                ISolidColorBrush b => WithAlpha(b.Color, b.Opacity),
                Color c => c,
                _ => throw new InvalidOperationException($"{value} is {v?.GetType().Name}"),
            };
        }
        Assert.DoesNotContain("{", value);
        return Color.Parse(value);
    }

    private static Color WithAlpha(Color c, double opacity) =>
        Color.FromArgb((byte)Math.Round(c.A * opacity), c.R, c.G, c.B);

    internal static Color Over(Color top, Color bottom)
    {
        var a = top.A / 255.0;
        byte Mix(byte t, byte b) => (byte)Math.Round(t * a + b * (1 - a));
        return Color.FromRgb(Mix(top.R, bottom.R), Mix(top.G, bottom.G), Mix(top.B, bottom.B));
    }

    internal static double Contrast(Color x, Color y)
    {
        static double Lin(byte v)
        {
            var s = v / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        static double L(Color c) => 0.2126 * Lin(c.R) + 0.7152 * Lin(c.G) + 0.0722 * Lin(c.B);
        var (hi, lo) = (Math.Max(L(x), L(y)), Math.Min(L(x), L(y)));
        return (hi + 0.05) / (lo + 0.05);
    }

    /// <summary>One coloured element: where its colour comes from, what it sits on, the bar.</summary>
    /// <param name="Surface">What lies under it, top first: theme keys, literals, or
    /// "file|anchor|property" for another element's source value. The page (AppMainBackground
    /// over black) is always added last.</param>
    /// <param name="Opacity">The element's (or its parent's) Opacity, applied to the colour.</param>
    public sealed record Case(string File, string Anchor, string Property, double Min, string[] Surface, double Opacity = 1)
    {
        public override string ToString() => $"{Path.GetFileName(File)} [{Anchor}] {Property}";
    }

    private static Color SurfaceColor(Noctis.App app, IEnumerable<string> layers)
    {
        var stack = layers.Concat(new[] { "{DynamicResource AppMainBackground}", "#000000" }).ToList();
        var color = Resolve(app, stack[^1]);
        for (var i = stack.Count - 2; i >= 0; i--)
        {
            var layer = stack[i];
            var parts = layer.Split('|');
            var value = parts.Length == 3 ? ReadValue(parts[0], parts[1], parts[2])
                : layer.StartsWith('#') || layer.StartsWith('{') ? layer
                : "{DynamicResource " + layer + "}";
            color = Over(Resolve(app, value), color);
        }
        return color;
    }

    /// <summary>Every theme on which a case falls under its bar, with both colours and the ratio.</summary>
    internal static List<string> Failures(IEnumerable<Case> cases)
    {
        var app = RealApp();
        var failures = new List<string>();
        var list = cases.ToList();
        try
        {
            foreach (var theme in Themes)
            {
                app.SetAccent("#E74856");
                app.SetTheme(theme);
                foreach (var c in list)
                {
                    var bg = SurfaceColor(app, c.Surface);
                    var fg = Over(WithAlpha(Resolve(app, ReadValue(c.File, c.Anchor, c.Property)), c.Opacity), bg);
                    var ratio = Contrast(fg, bg);
                    if (ratio < c.Min)
                        failures.Add($"{theme}: {c} = {fg} on {bg}: {ratio:F2} < {c.Min}");
                }
            }
        }
        finally
        {
            app.SetTheme(Noctis.App.ThemeGray);
        }
        return failures;
    }

    private static void AssertReadable(IEnumerable<Case> cases)
    {
        var failures = Failures(cases);
        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    private const string Settings = "src/Noctis/Views/SettingsView.axaml";
    private static readonly string[] SettingsCard = { "SystemControlBackgroundListLowBrush" };
    private static readonly string[] DialogCard = { "SystemControlBackgroundAltHighBrush" };

    /// <summary>Error, warning and gain text: the dark themes' pastel tones were 1.6-2.8:1 on
    /// Light (#FF6B6B on white 2.8, #F2C27A 1.6), and the brand red used for some errors is
    /// 2.9:1 on Gray's settings card.</summary>
    [AvaloniaFact]
    public void StatusText_IsReadableOnEveryTheme()
    {
        AssertReadable(new[]
        {
            new Case(Settings, "Text=\"{Binding Listing.Error, FallbackValue={x:Null}}\"", "Foreground", 4.5, SettingsCard),
            new Case(Settings, "Text=\"{Binding Installed.Error, FallbackValue={x:Null}}\"", "Foreground", 4.5, SettingsCard),
            new Case(Settings, "Selector=\"TextBlock.update-status-text.error\"", "Foreground", 4.5, SettingsCard),
            new Case(Settings, "Text=\"{Binding LaunchAtStartupError}\"", "Foreground", 4.5, SettingsCard),
            new Case(Settings, "x:Name=\"MiniPlayerFrostUnavailableNote\"", "Foreground", 4.5, SettingsCard),
            new Case(Settings, "Text=\"{Binding EqPresetSaveError}\"", "Foreground", 4.5, SettingsCard),
            new Case(Settings, "Text=\"{Binding DataFolderStatus}\"@2", "Foreground", 4.5, SettingsCard),
            new Case(Settings, "Text=\"{Binding WarningText}\"", "Foreground", 4.5, SettingsCard),
            new Case(Settings, "Text=\"{Binding PreservedCrashBanner}\"", "Foreground", 4.5, SettingsCard),
            new Case(Settings, "Text=\"{loc:T Settings.NoteRemovesAllArtwork}\"", "Foreground", 4.5, SettingsCard),
            // Two confirms use the line since 12-19: Clear Artwork Cache (first) and Reset Settings.
            new Case(Settings, "Text=\"{loc:T Settings.AreYouSureAction}\"@1", "Foreground", 4.5, SettingsCard),
            new Case(Settings, "Text=\"{loc:T Settings.AreYouSureAction}\"@2", "Foreground", 4.5, SettingsCard),
            // The account tile's; Create your account's pop-up shows it as popup-error (the case below).
            new Case(Settings, "Text=\"{Binding ServerUserError}\"@1", "Foreground", 4.5, SettingsCard),
            new Case(Settings, "Text=\"{Binding NoctisServerError}\"", "Foreground", 4.5, SettingsCard),
            new Case(Settings, "Text=\"{loc:T AccountSync.Remove}\"", "Foreground", 4.5, SettingsCard),
            // Sign out in Other computer's pop-up (design A, owner 12-17: the account tile's is a red menu row).
            new Case(Settings, "Text=\"{loc:T PcSync.SignOut}\"", "Foreground", 4.5, DialogCard),
            new Case(Settings, "x:Name=\"ComputerLinkErrorText\"", "Foreground", 4.5, SettingsCard),
            // Last.fm, ListenBrainz and music server errors: in the Integrations pop-up's card (design C, owner 12-17).
            new Case(Settings, "Selector=\"Border#IntegrationPopupCard TextBlock.popup-error\"", "Foreground", 4.5, DialogCard),
            new Case("src/Noctis/Views/SendToFolderDialog.axaml", "Selector=\"TextBlock.stf-error\"", "Foreground", 4.5, DialogCard),
            new Case("src/Noctis/Views/AudioConverterDialog.axaml", "Selector=\"TextBlock.cv-error\"", "Foreground", 4.5, DialogCard),
            new Case("src/Noctis/Views/BulkLyricsDialog.axaml", "Selector=\"TextBlock.status.failed\"", "Foreground", 4.5, DialogCard),
            new Case("src/Noctis/Views/BulkDiscogsGenresDialog.axaml", "Selector=\"TextBlock.status.failed\"", "Foreground", 4.5, DialogCard),
            new Case("src/Noctis/Views/LyricsStudioPanel.axaml", "Text=\"{Binding EditError}\"", "Foreground", 4.5, Array.Empty<string>()),
            new Case("src/Noctis/Views/MetadataWindow.axaml", "Text=\"{Binding SaveErrorMessage}\"", "Foreground", 4.5, DialogCard),
            new Case("src/Noctis/Views/MetadataWindow.axaml", "Text=\"{loc:T Metadata.Conflict}\"", "Foreground", 4.5,
                new[] { "src/Noctis/Views/MetadataWindow.axaml|IsVisible=\"{Binding ApplyRename}\">|Background", "SystemControlBackgroundAltHighBrush" }),
            new Case("src/Noctis/Controls/ShortcutKeyChip.axaml", "Text=\"{Binding ConflictMessage}\"", "Foreground", 4.5, SettingsCard),
            new Case("src/Noctis/Controls/ShortcutKeyChip.axaml", "Selector=\"Border.chip.conflict TextBlock\"", "Foreground", 3.0,
                new[] { "src/Noctis/Controls/ShortcutKeyChip.axaml|Selector=\"Border.chip.conflict\"|Background", "SystemControlBackgroundListLowBrush" }),
            new Case("src/Noctis/Views/MetadataSearchPanel.axaml", "Text=\"{Binding ProviderProblemText}\"", "Foreground", 4.5, DialogCard),
            new Case("src/Noctis/Views/MetadataSearchPanel.axaml", "Selector=\"Border.ms-conf.weak TextBlock\"", "Foreground", 4.5,
                new[] { "src/Noctis/Views/MetadataSearchPanel.axaml|Selector=\"Border.ms-conf.weak\"|Background", "SystemControlBackgroundAltHighBrush" }),
            new Case("src/Noctis/Views/StatisticsView.axaml", "Selector=\"Border.delta.up > TextBlock\"", "Foreground", 4.5,
                new[] { "src/Noctis/Views/StatisticsView.axaml|Selector=\"Border.delta.up\"|Background" }),
        });
    }

    /// <summary>The source of one element (from its anchor to <paramref name="end"/>).</summary>
    private static string Block(string file, string anchor, string end)
    {
        var text = File.ReadAllText(Path.Combine(RepoRoot(), file));
        var at = text.IndexOf(anchor, StringComparison.Ordinal);
        Assert.True(at >= 0, $"{file}: anchor not found: {anchor}");
        return text[at..text.IndexOf(end, at, StringComparison.Ordinal)];
    }

    /// <summary>Settings › About's update pill: its label, tick and spinner were fixed White on
    /// the accent (black-on-accent accents such as Lemon got white text) and, once checked, on a
    /// #26FFFFFF wash: "✓ Up to date" white on the white Light page (1.0:1). The download pill's
    /// track and text were white on white too. The accent swatches' selection ring was white
    /// (invisible on Light around a light accent) and the "+ Custom" theme tile's outline #55FFFFFF.</summary>
    [AvaloniaFact]
    public void SettingsPillsRingsAndTiles_AreVisibleOnEveryTheme()
    {
        const string upToDate = "Selector=\"StackPanel#AboutTabPanel Button.update-pill.up-to-date, StackPanel#AboutTabPanel Button.update-pill.checking\"";
        string[] themeTile = { "SystemControlBackgroundListLowBrush", "SystemControlBackgroundListLowBrush" };
        AssertReadable(new[]
        {
            new Case(Settings, upToDate, "Background", 1.1, SettingsCard),
            new Case(Settings, upToDate, "Foreground", 4.5, new[] { Settings + "|" + upToDate + "|Background", "SystemControlBackgroundListLowBrush" }),
            new Case(Settings, "Value=\"{Binding DownloadFraction}\"", "TrackBrush", 1.1, SettingsCard),
            new Case(Settings, "Text=\"{Binding DownloadPillText}\"", "Foreground", 4.5,
                new[] { Settings + "|Value=\"{Binding DownloadFraction}\"|TrackBrush", "SystemControlBackgroundListLowBrush" }),
            new Case(Settings, "Text=\"{Binding DownloadPercentText}\"", "Foreground", 4.5,
                new[] { Settings + "|Value=\"{Binding DownloadFraction}\"|TrackBrush", "SystemControlBackgroundListLowBrush" }),
            new Case(Settings, "IsVisible=\"{Binding IsActive}\"/>", "BorderBrush", 3.0, SettingsCard),
            new Case(Settings, "IsVisible=\"{Binding $parent[UserControl].((vm:SettingsViewModel)DataContext).IsCustomAccentSelected}\"/>", "BorderBrush", 3.0, SettingsCard),
            // The System tile (GitHub #292) is two halves, each with its own outline (the Gray
            // tile's and the Light tile's). The "+" tile is found by its own two lines.
            new Case(Settings, "Background=\"#1E1E1E\" CornerRadius=\"6,0,0,6\"", "Background", 1.2, themeTile), // 1.26 on Dark, the Gray tile's own look there
            new Case(Settings, "Background=\"#F5F5F5\" CornerRadius=\"0,6,6,0\"", "Background", 1.3, themeTile),
            new Case(Settings, "<Border Width=\"64\" Height=\"40\" CornerRadius=\"6\"\n                                        BorderBrush=\"{DynamicResource", "BorderBrush", 1.3, themeTile),
            new Case(Settings, "IsVisible=\"{Binding HasMatches}\"", "Background", 1.1, new[] { "SystemControlBackgroundListLowBrush" }),
            new Case(Settings, "MaxHeight=\"190\" Margin=\"0,12,0,0\"", "Background", 1.1, SettingsCard),
            new Case(Settings, "Padding=\"10,8\" Margin=\"0,8,0,0\"", "Background", 1.1, SettingsCard),
        });

        // The pill's own label, tick and spinner take the pill's foreground (accent label, or
        // the theme text once checked) instead of a fixed white.
        var pill = Block(Settings, "Classes=\"pill update-pill\"", "</Button>");
        Assert.DoesNotContain("\"White\"", pill);
    }

    /// <summary>Cover wells behind album / song artwork (#1AFFFFFF / #18FFFFFF): an album or
    /// song without a cover was an invisible square on Light (1.0:1, only the faint note glyph
    /// showed). ChipBackground is the same #1AFFFFFF on the dark themes and #14000000 on Light.</summary>
    [AvaloniaFact]
    public void CoverWells_AreVisibleOnEveryTheme()
    {
        var wells = new (string File, string Anchor)[]
        {
            ("src/Noctis/Views/LibraryAlbumsView.axaml", "Width=\"{Binding $parent[UserControl].((vm:LibraryAlbumsViewModel)DataContext).TileArtworkSize}\""),
            ("src/Noctis/Views/AlbumDetailView.axaml", "CornerRadius=\"6\"\n                                            ClipToBounds=\"True\"\n                                            Background=@1"),
            ("src/Noctis/Views/AlbumDetailView.axaml", "CornerRadius=\"6\"\n                                            ClipToBounds=\"True\"\n                                            Background=@2"),
            // Two wells with these lines: the album tile's and the Not in Library tile's (GitHub #277).
            ("src/Noctis/Views/ArtistDetailView.axaml", "CornerRadius=\"6\"\n                            ClipToBounds=\"True\"\n                            Background=@1"),
            ("src/Noctis/Views/ArtistDetailView.axaml", "CornerRadius=\"6\"\n                            ClipToBounds=\"True\"\n                            Background=@2"),
            ("src/Noctis/Views/ArtistDetailView.axaml", "<Border CornerRadius=\"8\" ClipToBounds=\"True\" Background="),
            ("src/Noctis/Views/FavoritesView.axaml", "CornerRadius=\"6\"\n                                                    ClipToBounds=\"True\"\n                                                    Background="),
            ("src/Noctis/Views/MoreByArtistView.axaml", "CornerRadius=\"6\"\n                                        ClipToBounds=\"True\"\n                                        Background="),
            ("src/Noctis/Views/LibrarySongsView.axaml", "Margin=\"0,0,10,0\"\n                                    VerticalAlignment=\"Center\"\n                                    Background="),
            // The list's row and the rows a selection drag adds to the card (GitHub #325).
            ("src/Noctis/Views/PlaylistView.axaml", "VerticalAlignment=\"Center\"\n                                            Background=@1"),
            ("src/Noctis/Views/PlaylistView.axaml", "VerticalAlignment=\"Center\"\n                                            Background=@2"),
            ("src/Noctis/Views/PlaylistView.axaml", "VerticalAlignment=\"Center\"\n                                                Background="),
            ("src/Noctis/Views/ServerView.axaml", "<Border Width=\"164\" Height=\"164\" CornerRadius=\"6\" ClipToBounds=\"True\""),
            ("src/Noctis/Views/ServerView.axaml", "<Border Grid.Column=\"0\" Width=\"140\" Height=\"140\" CornerRadius=\"8\" ClipToBounds=\"True\""),
            ("src/Noctis/Views/ServerView.axaml", "<Border Width=\"126\" Height=\"126\" CornerRadius=\"6\" ClipToBounds=\"True\""),
            ("src/Noctis/Views/AudioCdView.axaml", "<Border Grid.Column=\"0\" Width=\"120\" Height=\"120\" CornerRadius=\"60\""),
            ("src/Noctis/Controls/ArtworkChooserCard.axaml", "IsVisible=\"{Binding Poster, Converter={x:Static ObjectConverters.IsNull}}\""),
        };
        AssertReadable(wells.Select(w => new Case(w.File, w.Anchor, "Background", 1.1, Array.Empty<string>())));
    }

    /// <summary>Find Online (the metadata search panel, on the pop-up card): the Fields / Tracks
    /// switch marked the chosen half with #26FFFFFF only, the loading skeleton was #17FFFFFF,
    /// the picked result #1CFFFFFF and the local track number #80FFFFFF text: all white on the
    /// white Light card.</summary>
    [AvaloniaFact]
    public void FindOnlinePanel_IsVisibleOnEveryTheme()
    {
        const string f = "src/Noctis/Views/MetadataSearchPanel.axaml";
        AssertReadable(new[]
        {
            new Case(f, "Selector=\"Button.ms-seg.on /template/ ContentPresenter#PART_ContentPresenter\"", "Background", 1.1, DialogCard),
            new Case(f, "Selector=\"Border.ms-skel\"", "Background", 1.1, DialogCard),
            new Case(f, "Selector=\"ListBox.ms-results ListBoxItem:selected /template/ ContentPresenter#PART_ContentPresenter\"", "Background", 1.1, DialogCard),
            new Case(f, "Selector=\"Border.ms-conf\"", "Background", 1.1, DialogCard),
            new Case(f, "Selector=\"Border.ms-art\"", "Background", 1.1, DialogCard),
            new Case(f, "Selector=\"Ellipse.ms-dot\"", "Fill", 2.0, DialogCard),
            new Case(f, "Text=\"{Binding LocalNumber}\"", "Foreground", 3.0, DialogCard, 0.75),
        });
    }

    /// <summary>Edit Info: the picked tab's row (#1FFFFFFF), the synced-lyrics row being edited
    /// and the nudge buttons, the count chips and the rename preview box were white washes,
    /// gone on the Light card.</summary>
    [AvaloniaFact]
    public void EditInfo_IsVisibleOnEveryTheme()
    {
        const string f = "src/Noctis/Views/MetadataWindow.axaml";
        AssertReadable(new[]
        {
            new Case(f, "Selector=\"TabItem:selected /template/ Border#SidebarRow\"", "Background", 1.1, DialogCard),
            new Case(f, "Selector=\"Border.synced-row:focus-within\"", "Background", 1.1, DialogCard),
            new Case(f, "Selector=\"Button.synced-nudge\"", "Background", 1.1, DialogCard),
            new Case(f, "IsVisible=\"{Binding ArtworkDimensions, Converter={x:Static StringConverters.IsNotNullOrEmpty}}\">", "Background", 1.1, DialogCard),
            new Case(f, "IsVisible=\"{Binding HasSyncedLines}\">@1", "Background", 1.1, DialogCard),
            new Case(f, "IsVisible=\"{Binding ApplyRename}\">", "Background", 1.1, DialogCard),
        });
    }

    /// <summary>Discord 12-19 (Luwi): Settings › Playing Song Highlight "Title Only" leaves the playing
    /// row unfilled and draws its title in the accent, on the page as the artist / album links are.</summary>
    [AvaloniaFact]
    public void PlayingSongTitleOnly_TitleIsReadableOnEveryTheme()
    {
        AssertReadable(new[]
        {
            new Case("src/Noctis.UI/Assets/Styles.axaml", "Selector=\":is(Window).playing-title-only Border.now-playing TextBlock.one-line-explicit-title,", "Foreground", 3.0, Array.Empty<string>()),
            new Case("src/Noctis/Views/ArtistPageStyles.axaml", "Selector=\":is(Window).playing-title-only Button.song-row.playing TextBlock.song-row-title\"", "Foreground", 3.0, Array.Empty<string>()),
            new Case("src/Noctis/Views/HomeView.axaml", "Selector=\":is(Window).playing-title-only Border.chart-body.playing TextBlock.chart-title\"", "Foreground", 3.0, Array.Empty<string>()),
        });
    }

    /// <summary>The playlist's drag card was a fixed #E62A2A2A grey with the title in
    /// AccentForegroundBrush (black for light accents: 1.3:1 on the grey) and the artist in the
    /// theme's accent / secondary text (#99000000 on Light: 1.2:1). It follows the theme now.</summary>
    [AvaloniaFact]
    public void PlaylistDragCard_IsReadableOnEveryTheme()
    {
        const string f = "src/Noctis/Views/PlaylistView.axaml";
        string[] card = { f + "|x:Name=\"PlaylistDragPreview\"|Background" };
        AssertReadable(new[]
        {
            // The rows a selection drag adds (GitHub #325, PlaylistDragCardRow), then the held row.
            new Case(f, "Text=\"{Binding TitleDisplay}\"@2", "Foreground", 4.5, card),
            new Case(f, "Text=\"{Binding TitleDisplay}\"@3", "Foreground", 4.5, card),
            new Case(f, "Text=\"{Binding DurationFormatted}\"\n                                               FontSize=\"12\"@2", "Foreground", 3.0, card, 0.6),
            new Case(f, "Text=\"{Binding DurationFormatted}\"\n                                           FontSize=\"12\"", "Foreground", 3.0, card, 0.6),
            new Case("src/Noctis.UI/Assets/Styles.axaml", "Selector=\":is(Window).plain-track-links controls|HighlightTextBlock.accent-link, :is(Window).plain-track-links TextBlock.accent-link\"", "Foreground", 3.0, card),
        });
    }

    /// <summary>Lyrics Studio, the LRC editor, the playlist page and two pop-ups drew their chips,
    /// selected rows, skeletons and the add buttons' rings as white washes: 1.00:1 on Light.</summary>
    [AvaloniaFact]
    public void ChipsRowsAndRings_AreVisibleOnEveryTheme()
    {
        const string studio = "src/Noctis/Views/LyricsStudioPanel.axaml";
        const string lrc = "src/Noctis/Views/LrcEditorDialog.axaml";
        const string playlist = "src/Noctis/Views/PlaylistView.axaml";
        string[] studioCard = { studio + "|Selector=\"Border.studio-card\"|Background" };
        string[] lrcCard = { "SystemControlBackgroundChromeMediumBrush" };
        AssertReadable(new[]
        {
            new Case(studio, "Selector=\"ListBox.queue ListBoxItem:selected /template/ ContentPresenter,", "Background", 1.1, studioCard),
            new Case(studio, "Selector=\"Border.stage-step.active\"", "Background", 1.1, studioCard),
            new Case(studio, "Selector=\"Border.review-line.selected\"", "Background", 1.1, studioCard),
            new Case(studio, "Selector=\"Button.time-pill\"", "Background", 1.1, studioCard),
            new Case(studio, "Selector=\"Button.word-chip\"", "Background", 1.1, studioCard),
            new Case(studio, "Selector=\"Button.word-toggle\"", "Background", 1.1, studioCard),
            new Case(studio, "Selector=\"Border.stage-step Ellipse.stage-dot\"", "Fill", 2.0, studioCard),
            // The step flow (owner 12-16): the step bar's dots and joins on the page, the songs' state pills on their cards.
            new Case(studio, "Selector=\"Button.step-btn Ellipse.step-dot\"", "Fill", 1.1, Array.Empty<string>()),
            new Case(studio, "Selector=\"Border.step-line\"", "Background", 1.1, Array.Empty<string>()),
            new Case(studio, "Selector=\"Border.state-pill\"", "Background", 1.1, studioCard),
            new Case(lrc, "Selector=\"Button.lrc-pill\"", "Background", 1.1, lrcCard),
            new Case(lrc, "Selector=\"Button.lrc-nudge\"", "Background", 1.1, lrcCard),
            new Case(playlist, "Selector=\"Button.suggest-add\"", "BorderBrush", 1.3, Array.Empty<string>()),
            new Case(playlist, "Selector=\"Button.neutral-desc-btn:pointerover /template/ ContentPresenter\"", "Background", 1.1, Array.Empty<string>()),
            new Case("src/Noctis/Views/PlaylistImportDialog.axaml", "Selector=\"Border.pi-skel\"", "Background", 1.1, DialogCard),
            new Case("src/Noctis/Views/LyricsBackgroundPickerDialog.axaml", "Selector=\"Border.lbg-art\"", "Background", 1.1, DialogCard),
        });
    }

    /// <summary>Search matches in song / album / artist names were the control's own #FFE066:
    /// 1.30:1 on the white Light page, 1.14:1 on a cream custom page.</summary>
    [AvaloniaFact]
    public void SearchMatchText_IsReadableOnEveryTheme()
    {
        const string styles = "src/Noctis.UI/Assets/Styles.axaml";
        AssertReadable(new[]
        {
            new Case(styles, "Selector=\"controls|HighlightTextBlock\"", "HighlightForeground", 4.5, Array.Empty<string>()),
            new Case(styles, "Selector=\"controls|HighlightTextBlock\"", "HighlightForeground", 4.5, new[] { "TrackListHoverBrush" }),
        });
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.LogicalTree;

namespace Noctis.Helpers;

/// <summary>
/// Settings search without a hand-maintained keyword list: every <c>Border.setting-card</c>
/// in every tab is indexed by the text of the TextBlocks it contains (card titles,
/// descriptions, row labels). A query hides non-matching cards by adding the
/// <see cref="HiddenClass"/> class — a style, not a local IsVisible value, so cards whose
/// visibility is bound to a toggle keep their binding intact.
/// </summary>
public sealed class SettingsSearchIndex
{
    public const string CardClass = "setting-card";
    public const string HiddenClass = "search-hidden";

    /// <summary>On a sub-tab's container (SettingsSubTabPage, layout B): hidden because another
    /// sub-tab is picked, not because the page gates its cards off, so its cards still count
    /// (the rail's badges count hits in every sub-tab).</summary>
    public const string SubTabPageClass = "settings-subtab";

    /// <summary>On every fold that a switch in the same card opens (Song Transitions, Discord Rich
    /// Presence, Skip Silence, Music Videos, ...): its rows stay searchable while it is shut, so
    /// "AutoMix" or a Discord option finds the card and its switch (12-13: they found nothing
    /// while the switch was off). Also on the Last.fm and ListenBrainz options, which open on
    /// signing in: a search for one while signed out finds the card with its Connect button.
    /// Rows hidden for any other reason (platform, Developer Mode, a
    /// feature off elsewhere, a status) still don't count. SettingsSearchFoldMarkerTests keeps
    /// every switch-opened fold in SettingsView marked.</summary>
    public const string SearchWhileFoldedClass = "search-while-folded";

    /// <summary>
    /// What a card stands for that is not inside it (owner 12-17, Integrations design C: a tile's
    /// options live in its pop-up over the sheet). The body's text counts as the card's own, read
    /// as the pop-up would show it: the body itself being shut (no pop-up open) does not hide it,
    /// rows hidden inside it still do (unless marked <see cref="SearchWhileFoldedClass"/>).
    /// </summary>
    public static readonly AttachedProperty<Control?> SearchBodyProperty =
        AvaloniaProperty.RegisterAttached<SettingsSearchIndex, Border, Control?>("SearchBody");

    public static void SetSearchBody(Border card, Control? body) => card.SetValue(SearchBodyProperty, body);
    public static Control? GetSearchBody(Border card) => card.GetValue(SearchBodyProperty);

    public sealed record Entry(string Tab, Border Card, Control Panel, IReadOnlyList<TextBlock> Blocks, Control? Body = null)
    {
        /// <summary>
        /// Section name plus the text of the rows the page shows right now. Read at query
        /// time: a row gated off by a binding (a Windows-only switch on macOS, a parent
        /// toggle) must not make its card a hit for a word the user cannot see in it. A fold
        /// marked <see cref="SearchWhileFoldedClass"/> is the exception: its card's own switch
        /// opens it.
        /// </summary>
        public string Text => Tab + ' ' + TabLabel + ' ' + string.Join(' ', Blocks
            .Where(t => !string.IsNullOrWhiteSpace(t.Text) && IsShownInCard(t))
            .Select(t => t.Text));

        /// <summary>The section's name as the rail shows it, in the UI language: <see cref="Tab"/>
        /// is the English key, so "Über" found nothing in German while "about" did.</summary>
        private string TabLabel => Localization.Loc.T(ViewModels.SettingsViewModel.TabLabelKey(Tab));

        private bool IsShownInCard(TextBlock block)
        {
            for (ILogical? v = block; v != null && !ReferenceEquals(v, Card) && !ReferenceEquals(v, Body); v = v.LogicalParent)
                if (v is Visual { IsVisible: false } hidden && !hidden.Classes.Contains(SearchWhileFoldedClass)) return false;
            return true;
        }

        /// <summary>
        /// Visible for reasons other than the search itself: a card gated off by a
        /// binding (platform, Developer Mode, a parent toggle) must neither count as a
        /// hit nor be jumped to, or the badge points at something the user cannot see.
        /// </summary>
        public bool IsNaturallyVisible
        {
            get
            {
                for (ILogical? v = Card; v != null && !ReferenceEquals(v, Panel); v = v.LogicalParent)
                {
                    if (v is not Visual visual) continue;
                    if (visual.IsVisible) continue;
                    // Hidden by us, not by the page: still a real card.
                    if (ReferenceEquals(v, Card) && Card.Classes.Contains(HiddenClass)) continue;
                    // In a sub-tab that is not picked: still a real card.
                    if (visual.Classes.Contains(SubTabPageClass)) continue;
                    return false;
                }
                return true;
            }
        }
    }

    private readonly List<Entry> _entries;

    private SettingsSearchIndex(List<Entry> entries) => _entries = entries;

    public IReadOnlyList<Entry> Entries => _entries;

    /// <summary>Walk each tab panel's logical tree for setting cards and their text.</summary>
    public static SettingsSearchIndex Build(IEnumerable<(string Tab, Control Panel)> tabPanels)
    {
        var entries = new List<Entry>();
        foreach (var (tab, panel) in tabPanels)
        {
            foreach (var card in panel.GetLogicalDescendants().OfType<Border>())
            {
                if (!card.Classes.Contains(CardClass)) continue;
                // The section name is part of the text so "audio" or "about" finds the
                // section's cards, the way a person would expect. Selectable text (the
                // Developer session log) is content, not a setting's label.
                var body = GetSearchBody(card);
                var blocks = card.GetLogicalDescendants()
                    .Concat(body?.GetLogicalDescendants() ?? Enumerable.Empty<ILogical>())
                    .OfType<TextBlock>()
                    .Where(t => t is not SelectableTextBlock)
                    .ToList();
                entries.Add(new Entry(tab, card, panel, blocks, body));
            }
        }
        return new SettingsSearchIndex(entries);
    }

    private static string[] Tokens(string query)
        => query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static bool Matches(Entry e, string[] tokens)
    {
        // Text is read from the page each time: once per card, not once per word.
        var text = e.Text;
        return tokens.All(t => text.Contains(t, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Cards matching every word of the query; empty query → nothing.</summary>
    public IReadOnlyList<Entry> Query(string query)
    {
        var tokens = Tokens(query);
        if (tokens.Length == 0) return Array.Empty<Entry>();
        return _entries.Where(e => e.IsNaturallyVisible && Matches(e, tokens)).ToList();
    }

    /// <summary>Hide non-matching cards; an empty query shows everything again.</summary>
    public void Apply(string query)
    {
        var tokens = Tokens(query);
        foreach (var e in _entries)
        {
            // Only cards the page shows get the class: it must mean "hidden by search"
            // and nothing else, or IsNaturallyVisible could not tell the two apart.
            var hide = tokens.Length > 0 && e.IsNaturallyVisible && !Matches(e, tokens);
            if (hide) e.Card.Classes.Add(HiddenClass);
            else e.Card.Classes.Remove(HiddenClass);
        }
        HideEmptySectionTitles(tokens.Length > 0);
    }

    public const string SectionTitleClass = "section-title";

    /// <summary>
    /// A section title whose cards the search all hid goes with them (12-13: "Scrobbling" stood
    /// alone under the Discord card a search had found). Its cards are the ones between it and
    /// the next title in the same panel; a title set inside something else (a header row with
    /// buttons) is left as it is.
    /// </summary>
    private void HideEmptySectionTitles(bool searching)
    {
        foreach (var (title, cards) in _titleGroups ??= TitleGroups())
        {
            var hide = searching && cards.Count > 0 && cards.All(c => c.Classes.Contains(HiddenClass) || !c.IsVisible);
            if (hide) title.Classes.Add(HiddenClass);
            else title.Classes.Remove(HiddenClass);
        }
    }

    // Each section title with the cards it heads, found once (12-19): walking every page's whole
    // tree for them on each keystroke was most of a keystroke's work (~1 MB of iterators per key
    // over the thirteen pages). The pages' titles and cards are fixed XAML; only their classes
    // and visibility change, and those are still read on every query.
    private List<(TextBlock Title, List<Border> Cards)>? _titleGroups;

    private List<(TextBlock Title, List<Border> Cards)> TitleGroups()
    {
        var groups = new List<(TextBlock, List<Border>)>();
        foreach (var panel in _entries.Select(e => e.Panel).Distinct())
        {
            foreach (var title in panel.GetLogicalDescendants().OfType<TextBlock>().Where(t => t.Classes.Contains(SectionTitleClass)))
            {
                var cards = title.Parent is Panel host
                    ? host.Children.SkipWhile(c => !ReferenceEquals(c, title)).Skip(1)
                        .TakeWhile(c => !HasSectionTitle(c))
                        .SelectMany(CardsOf).ToList()
                    : new List<Border>();
                groups.Add((title, cards));
            }
        }
        return groups;
    }

    private static bool HasSectionTitle(Control c) =>
        c.Classes.Contains(SectionTitleClass)
        || c.GetLogicalDescendants().OfType<TextBlock>().Any(t => t.Classes.Contains(SectionTitleClass));

    private static IEnumerable<Border> CardsOf(Control c)
    {
        if (c is Border self && self.Classes.Contains(CardClass)) return new[] { self };
        return c.GetLogicalDescendants().OfType<Border>().Where(b => b.Classes.Contains(CardClass));
    }

    public IReadOnlyDictionary<string, int> CountByTab(string query)
        => Query(query).GroupBy(e => e.Tab).ToDictionary(g => g.Key, g => g.Count());

    /// <summary>First hit, preferring the tab the user is already on.</summary>
    public Entry? FirstMatch(string query, string preferTab)
    {
        var hits = Query(query);
        return hits.FirstOrDefault(e => e.Tab == preferTab) ?? hits.FirstOrDefault();
    }
}

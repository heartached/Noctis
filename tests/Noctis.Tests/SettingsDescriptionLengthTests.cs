using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Owner rule (12-17): a Settings description is ONE short simple sentence, like the Album Page
/// Colour row's ("Tints each album page with the colour of its cover.", 51 characters). Every
/// grey description line in SettingsView (its rows, tiles and pop-ups) is read from the English
/// strings and must be one sentence of at most <see cref="MaxLength"/> characters: about one line
/// in a Settings row at the default window size.
/// </summary>
public class SettingsDescriptionLengthTests
{
    /// <summary>The Album Page Colour row's 51 characters and a half again: still one line.</summary>
    private const int MaxLength = 75;

    /// <summary>A sentence ends at . ! ? before a capital or a quote; "feat. X" is not an end.</summary>
    private static readonly Regex SentenceBreak = new(@"(?<=[.!?])(?<!\bfeat\.)\s+(?=[A-Z""(])");

    private static readonly XNamespace Avalonia = "https://github.com/avaloniaui";

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Noctis.sln"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repo root not found");
    }

    /// <summary>The keys of SettingsView's description lines: a TextBlock whose text is a
    /// localized string and that is not a title (not bold) but a dimmed, wrapping or pop-up line.</summary>
    internal static IReadOnlyList<(string Key, int Line)> DescriptionKeys()
    {
        var path = Path.Combine(RepoRoot(), "src", "Noctis", "Views", "SettingsView.axaml");
        var doc = XDocument.Load(path, LoadOptions.SetLineInfo);
        var keys = new List<(string, int)>();
        foreach (var tb in doc.Descendants(Avalonia + "TextBlock"))
        {
            var text = (string?)tb.Attribute("Text");
            var m = text == null ? null : Regex.Match(text, @"^\{loc:T ([\w.]+)");
            if (m is not { Success: true }) continue;
            var weight = (string?)tb.Attribute("FontWeight");
            if (weight is "SemiBold" or "Bold") continue;
            var opacity = double.TryParse((string?)tb.Attribute("Opacity"), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var o) ? o : 1.0;
            var classes = (string?)tb.Attribute("Classes") ?? "";
            var isLine = (opacity >= 0.3 && opacity < 0.9)
                         || (string?)tb.Attribute("TextWrapping") == "Wrap"
                         || Regex.IsMatch(classes, @"popup-line|hint|desc|subtitle");
            if (isLine) keys.Add((m.Groups[1].Value, ((IXmlLineInfo)tb).LineNumber));
        }
        return keys;
    }

    private static Dictionary<string, string> English()
    {
        var path = Path.Combine(RepoRoot(), "src", "Noctis.UI", "Localization", "Strings.resx");
        return XDocument.Load(path).Root!.Elements("data")
            .ToDictionary(d => (string)d.Attribute("name")!, d => (string?)d.Element("value") ?? "");
    }

    [Fact]
    public void EverySettingsDescription_IsOneShortSentence()
    {
        var en = English();
        var keys = DescriptionKeys();
        Assert.True(keys.Count > 200, $"only {keys.Count} description lines found: the scan broke");
        // The reference row the rule is named after is among them.
        Assert.Contains(keys, k => k.Key == "Settings.TintEachAlbumS");

        // Lines the view model or a style puts there: each tab's description, the fanart.tv key
        // hint, why Mono / Balance are off, the lyrics background row (a style-dressed TextBlock).
        keys = keys.Concat(en.Keys.Where(k => k.StartsWith("Settings.Desc.", StringComparison.Ordinal))
                .Concat(new[]
                {
                    "Settings.FanartApiKeyDesc", "Settings.FanartApiKeyOptionalDesc", "Settings.ChannelMixExclusiveNote",
                    "Settings.ChannelMixUnavailableNote", "Settings.LyricsBackgroundColorHint", "PcSync.AccountHelp",
                })
                .Select(k => (k, 0)))
            .ToList();

        var bad = new List<string>();
        foreach (var (key, line) in keys.DistinctBy(k => k.Key))
        {
            if (!en.TryGetValue(key, out var value)) continue; // LocalizationTests owns missing keys
            var sentences = SentenceBreak.Split(value.Trim()).Count(s => s.Length > 0);
            if (sentences > 1 || value.Length > MaxLength)
                bad.Add($"line {line} {key} ({value.Length} chars, {sentences} sentences): {value}");
        }
        Assert.True(bad.Count == 0, "Settings descriptions must be one short sentence:\n" + string.Join("\n", bad));
    }

    [Fact]
    public void TheSentenceRule_CountsWhatItShould()
    {
        Assert.Single(SentenceBreak.Split("Turns \"(feat. X)\" in song titles into artist credits."));
        Assert.Equal(2, SentenceBreak.Split("Copy it now. You won't see it again.").Length);
        Assert.Equal(2, SentenceBreak.Split("Sorts \"The Beatles\" under B. Names still show in full.").Length);
    }
}

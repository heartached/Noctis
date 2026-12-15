using System.IO;
using System.Text.RegularExpressions;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Owner 12-14: the phone's buttons answer a touch the same way everywhere, as the desktop's do.
/// One press per kind (MobileStyles): the button dims to 0.6 and, unless it is a full-width row,
/// settles to 0.96, both eased (120 ms / 160 ms, CubicEaseOut). Read from every phone .axaml file,
/// so a new button or a page's own style is covered too: every Button and ToggleButton has a
/// press, every press dims to 0.6 and shrinks to 0.96 if it shrinks, and every class that dims
/// eases its Opacity (a dim that snaps in and out read as a glitch beside the eased ones).
/// </summary>
public class MobilePressFeedbackTests
{
    /// <summary>Buttons answering in their own way: the album note's close circle lights its fill
    /// (Apple's sheet close), the lyrics page's pills and lines are that page's, Now Playing's
    /// transport circles are TransportGlyph's, a colour swatch only shrinks (a dimmed colour would
    /// misstate it).</summary>
    private static readonly HashSet<string> OwnPress = new() { "#NoteClose", "lyrics-pill", "lyric-line", "tx", "swatch" };

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            if (Directory.Exists(Path.Combine(dir.FullName, "src", "Noctis.Mobile", "Views"))) return dir.FullName;
        throw new DirectoryNotFoundException("repo root");
    }

    private static Dictionary<string, string> Files() =>
        Directory.EnumerateFiles(Path.Combine(RepoRoot(), "src", "Noctis.Mobile", "Views"), "*.axaml", SearchOption.AllDirectories)
            .ToDictionary(f => Path.GetRelativePath(RepoRoot(), f), File.ReadAllText);

    /// <summary>Every &lt;Style Selector="..."&gt; ... &lt;/Style&gt; (styles do not nest).</summary>
    private static IEnumerable<(string File, string Selector, string Body)> Styles(Dictionary<string, string> files)
    {
        foreach (var (file, text) in files)
            foreach (Match m in Regex.Matches(text, @"<Style\s+Selector=""([^""]+)""\s*>(.*?)</Style>", RegexOptions.Singleline))
                yield return (file, m.Groups[1].Value, m.Groups[2].Value);
    }

    /// <summary>The classes (and #names) a selector part presses: "Button.icon.mini:pressed" → icon, mini.</summary>
    private static IEnumerable<string> PressedKeys(string part)
    {
        var m = Regex.Match(part, @"(?:Button|ToggleButton)((?:\.[\w-]+)*)(#[\w]+)?((?:\.[\w-]+)*):pressed\s*$");
        if (!m.Success) yield break;
        foreach (var c in (m.Groups[1].Value + m.Groups[3].Value).Split('.', StringSplitOptions.RemoveEmptyEntries)) yield return c;
        if (m.Groups[2].Success) yield return m.Groups[2].Value;
    }

    private static string? Setter(string body, string property)
    {
        var m = Regex.Match(body, $@"<Setter\s+Property=""{property}""\s+Value=""([^""]+)""");
        return m.Success ? m.Groups[1].Value : null;
    }

    [Fact]
    public void EveryPhoneButton_HasAPress()
    {
        var files = Files();
        var pressed = new HashSet<string>(OwnPress);
        foreach (var (_, selector, _) in Styles(files))
            foreach (var part in selector.Split(','))
                if (!part.Contains("/template/"))
                    pressed.UnionWith(PressedKeys(part.Trim()));

        var bare = new List<string>();
        foreach (var (file, text) in files)
            foreach (Match m in Regex.Matches(text, @"<(Button|ToggleButton)\b([^>]*)>"))
            {
                var classes = Regex.Match(m.Groups[2].Value, @"\bClasses=""([^""]*)""") is { Success: true } c
                    ? c.Groups[1].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries) : Array.Empty<string>();
                var name = Regex.Match(m.Groups[2].Value, @"\bName=""([^""]*)""") is { Success: true } n ? "#" + n.Groups[1].Value : null;
                if (classes.Any(pressed.Contains) || (name != null && pressed.Contains(name))) continue;
                bare.Add($"{file}:{text[..m.Index].Count(ch => ch == '\n') + 1} {m.Groups[1].Value} {name} [{string.Join(' ', classes)}]");
            }
        Assert.True(bare.Count == 0, "no press feedback:\n" + string.Join("\n", bare));
    }

    [Fact]
    public void EveryPress_DimsAndShrinksAlike_AndEases()
    {
        var files = Files();
        var styles = Styles(files).ToList();
        var wrong = new List<string>();
        var dims = new HashSet<string>();
        foreach (var (file, selector, body) in styles)
        {
            var keys = selector.Split(',').Where(p => !p.Contains("/template/")).SelectMany(p => PressedKeys(p.Trim())).ToList();
            if (keys.Count == 0 || keys.Any(OwnPress.Contains)) continue;
            var opacity = Setter(body, "Opacity");
            var transform = Setter(body, "RenderTransform");
            if (opacity != null && opacity != "0.6") wrong.Add($"{file} {selector}: Opacity {opacity}, not 0.6");
            if (transform != null && transform != "scale(0.96)") wrong.Add($"{file} {selector}: {transform}, not scale(0.96)");
            if (opacity != null) dims.UnionWith(keys.Where(k => !k.StartsWith('#')));
        }

        // A class that dims eases its Opacity: some style naming the class (no state) carries the transition.
        foreach (var key in dims)
        {
            var eases = styles.Any(s => s.Body.Contains(@"<DoubleTransition Property=""Opacity""")
                && s.Selector.Split(',').Any(p => Regex.IsMatch(p.Trim(), $@"(?:Button|ToggleButton)(?:\.[\w-]+)*\.{Regex.Escape(key)}(?:\.[\w-]+)*$")));
            if (!eases) wrong.Add($"Button.{key} dims on press with no Opacity transition");
        }
        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }
}

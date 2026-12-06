using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Noctis.Controls;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// GitHub #271 (Persian UI), Arabic too: the desktop lays every TextBlock out left to right, so a
/// Persian or Arabic UI string's closing "…" / "؟" / "." sat at its right end (where a right-to-left
/// reader starts) and "12 آهنگ" put the count after the word. AutoTextDirection (App.axaml, every
/// TextBlock) reads such a text as a right-to-left paragraph and keeps it at the layout's edge.
/// </summary>
public class AutoTextDirectionTests
{
    private const string Ellipsis = "افزودن به لیست پخش…";     // "Add to Playlist…"
    private const string Question = "این آهنگ حذف شود؟";        // a confirmation
    private const string Count = "12 آهنگ";                     // "{0} songs" with 12
    private const string ArabicEllipsis = "إضافة إلى قائمة التشغيل…";

    private static (TextBlock text, Window win) Mount(string text, bool auto, TextAlignment? alignment = null, double width = 800)
    {
        var t = new TextBlock { Text = text, FontSize = 20, Width = width, HorizontalAlignment = HorizontalAlignment.Left };
        if (alignment is { } a) t.TextAlignment = a;
        if (auto) AutoTextDirection.SetIsEnabled(t, true);
        var win = new Window { Width = 1000, Height = 200, Content = new StackPanel { Children = { t } } };
        win.Show();
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
        return (t, win);
    }

    /// <summary>Where character <paramref name="index"/> is drawn, in the window (mirroring included).</summary>
    private static double X(TextBlock t, Window win, int index)
    {
        var rect = t.TextLayout.HitTestTextPosition(index);
        return t.TranslatePoint(new Point(rect.X + rect.Width / 2, rect.Y + 1), win)!.Value.X;
    }

    [AvaloniaTheory]
    [InlineData(Ellipsis)]
    [InlineData(ArabicEllipsis)]   // ("؟" itself is a strong Arabic letter for the bidi rules: not broken)
    public void Before_ALeftToRightParagraph_PutsTheClosingMarkWhereTheReaderStarts(string text)
    {
        var (t, win) = Mount(text, auto: false);
        try { Assert.True(X(t, win, text.Length - 1) > X(t, win, 0), "the closing mark sits right of the first letter"); }
        finally { win.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(Ellipsis)]
    [InlineData(Question)]
    [InlineData(ArabicEllipsis)]
    public void TheClosingMark_EndsTheSentence_OnTheLeft(string text)
    {
        var (t, win) = Mount(text, auto: true);
        try
        {
            Assert.Equal(FlowDirection.RightToLeft, t.FlowDirection);
            Assert.True(X(t, win, text.Length - 1) < X(t, win, 0), "the closing mark sits left of the first letter");
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public void ACount_ComesFirst_ReadingFromTheRight()
    {
        var (before, w1) = Mount(Count, auto: false);
        try { Assert.True(X(before, w1, 0) < X(before, w1, 3), "before: 12 left of the word"); }
        finally { w1.Close(); }

        var (t, win) = Mount(Count, auto: true);
        try { Assert.True(X(t, win, 0) > X(t, win, 3), "the count is right of the word"); }
        finally { win.Close(); }
    }

    /// <summary>The text keeps to the left-to-right layout's edges: Start (the default) and Left at
    /// the left, End and Right at the right, Center in the middle.</summary>
    [AvaloniaTheory]
    [InlineData(TextAlignment.Start, "left")]
    [InlineData(TextAlignment.Left, "left")]
    [InlineData(TextAlignment.End, "right")]
    [InlineData(TextAlignment.Right, "right")]
    [InlineData(TextAlignment.Center, "center")]
    public void TheText_StaysAtTheLayoutsEdge(TextAlignment alignment, string edge)
    {
        var (t, win) = Mount(Ellipsis, auto: true, alignment);
        try
        {
            var xs = Enumerable.Range(0, Ellipsis.Length).Select(i => X(t, win, i)).ToList();
            double left = xs.Min(), right = xs.Max();
            switch (edge)
            {
                case "left": Assert.True(left < 30, $"left {left}"); break;
                case "right": Assert.True(right > 770, $"right {right}"); break;
                default: Assert.True(left > 30 && right < 770 && System.Math.Abs((left + right) / 2 - 400) < 30, $"{left}..{right}"); break;
            }
        }
        finally { win.Close(); }
    }

    /// <summary>Persian writes a ZWNJ inside words ("علاقه‌مندی‌ها", Favorites). In a left-to-right
    /// paragraph Avalonia puts the joiner in a left-to-right run of its own (PersianJoinerOrderTests),
    /// so the menu read "ها‌مندی‌علاقه". Menu item headers are AccessText, which turns too.</summary>
    [AvaloniaFact]
    public void APersianWordWithAJoiner_KeepsItsHalvesInOrder_InATextBlockAndAMenuHeader()
    {
        const string word = "علاقه‌مندی‌ها";
        var last = word.Length - 1;
        var (before, w1) = Mount(word, auto: false);
        try { Assert.True(X(before, w1, 0) < X(before, w1, last), "before: the first half is drawn left of the last"); }
        finally { w1.Close(); }

        var (t, win) = Mount(word, auto: true);
        try { Assert.True(X(t, win, 0) > X(t, win, last), "the word's first letter is its rightmost"); }
        finally { win.Close(); }

        var access = new AccessText { Text = word };
        AutoTextDirection.SetIsEnabled(access, true);
        var w2 = new Window { Width = 600, Height = 100, Content = new StackPanel { Children = { access } } };
        w2.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(FlowDirection.RightToLeft, access.FlowDirection);
            Assert.True(X(access, w2, 0) > X(access, w2, last));
        }
        finally { w2.Close(); }
    }

    [AvaloniaFact]
    public void LatinText_IsLeftAlone_AndATextThatTurnsLatinTurnsBack()
    {
        var (t, win) = Mount("Add to Playlist…", auto: true);
        try
        {
            Assert.False(t.IsSet(Visual.FlowDirectionProperty));
            t.Text = Ellipsis;
            Assert.Equal(FlowDirection.RightToLeft, t.FlowDirection);
            Assert.Equal(TextAlignment.End, t.TextAlignment);
            t.Text = "3:42";   // no letter: the layout's direction
            Assert.False(t.IsSet(Visual.FlowDirectionProperty));
            Assert.Equal(TextAlignment.Start, t.TextAlignment);
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public void ADirectionTheXamlSets_IsNotTouched()
    {
        var t = new TextBlock { Text = Ellipsis };
        t.Bind(Visual.FlowDirectionProperty, new Binding { Source = FlowDirection.LeftToRight });
        AutoTextDirection.SetIsEnabled(t, true);
        var win = new Window { Content = t };
        win.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(FlowDirection.LeftToRight, t.FlowDirection);
            Assert.Equal(TextAlignment.Start, t.TextAlignment);
        }
        finally { win.Close(); }
    }
}

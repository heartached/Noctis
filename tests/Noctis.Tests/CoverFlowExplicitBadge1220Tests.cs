using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using Noctis.Controls;
using Noctis.Localization;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Owner 12-20, the Cover Flow page: in all three layouts (Classic, Cascade, Collage) the E
/// badge is the Albums tile's (compact, an 8 px glyph, 4 px after the title, centred on the
/// title line), and the Cascade layout's text column has no "NOW PLAYING" over the title and no
/// next-song line (first its "UP NEXT" label went, then the line itself).
/// </summary>
public class CoverFlowExplicitBadge1220Tests
{
    private static string FindRepoRoot()
    {
        var dir = new System.IO.DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !System.IO.File.Exists(System.IO.Path.Combine(dir.FullName, "Noctis.sln"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repo root not found");
    }

    private static void AssertAlbumsBadge(Border badge)
    {
        Assert.Contains("explicit-badge", badge.Classes);
        Assert.Contains("compact", badge.Classes);
        Assert.Equal(Avalonia.Layout.VerticalAlignment.Center, badge.VerticalAlignment);
        var glyph = Assert.IsType<TextBlock>(badge.Child);
        Assert.Contains("compact", glyph.Classes);
        Assert.Equal(8, glyph.FontSize);
        Assert.Equal(0.9, glyph.Opacity);
    }

    [AvaloniaFact]
    public void Cascade_HasNoNowPlayingAndNoUpNextLabel_AndTheSmallBadge()
    {
        AddToPlaylistDialogTests.EnsureAppStyles();
        var view = new CoverFlowView();
        var info = view.FindControl<StackPanel>("InfoStack")!;
        var texts = info.GetLogicalDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
        Assert.DoesNotContain(Loc.T("CoverFlow.NOWPLAYING"), texts);
        Assert.DoesNotContain("UP NEXT", texts);
        // The column is the playing song only: title, artist, album. No next-song line.
        Assert.IsType<MarqueeTextBlock>(info.Children[0]);
        Assert.Null(view.FindControl<StackPanel>("UpNextStack"));
        Assert.Equal(new[] { "TitleMarquee", "ArtistLink", "AlbumLink" }, info.Children.Select(c => c.Name));
        Assert.DoesNotContain("Row[8]", System.IO.File.ReadAllText(System.IO.Path.Combine(FindRepoRoot(), "src", "Noctis", "Views", "CoverFlowView.axaml"))
            .Split("NOW-PLAYING COLUMN")[1]);

        var title = view.FindControl<MarqueeTextBlock>("TitleMarquee")!;
        var badge = Assert.IsType<Border>(title.InlineContent);
        AssertAlbumsBadge(badge);
        // The marquee's own 6 px gap less 2: the Albums tile's 4.
        Assert.Equal(new Thickness(-2, 0, 0, 0), badge.Margin);
    }

    [AvaloniaFact]
    public void Collage_Captions_CarryTheSmallBadge_FourPixelsAfterTheTitle()
    {
        AddToPlaylistDialogTests.EnsureAppStyles();
        var view = new CoverFlowView();
        var centre = view.FindControl<Border>("CollageCenterCover")!;
        var marquees = centre.GetLogicalDescendants().OfType<MarqueeTextBlock>().Where(m => m.InlineContent != null).ToList();
        var badge = Assert.IsType<Border>(Assert.Single(marquees).InlineContent);
        AssertAlbumsBadge(badge);
        Assert.Equal(new Thickness(-2, 0, 0, 0), badge.Margin);
    }

    [AvaloniaFact]
    public void Classic_Card_CarriesTheSmallBadge_FourPixelsAfterTheTitle()
    {
        AddToPlaylistDialogTests.EnsureAppStyles();
        var card = new CoverFlowCard { Title = "Faucet Failure", Artist = "Ski Mask the Slump God", IsExplicit = true };
        var window = new Window { Width = 500, Height = 500, Content = card };
        window.Show();
        try
        {
            window.UpdateLayout();
            var badge = card.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains("explicit-badge"));
            AssertAlbumsBadge(badge);
            Assert.True(badge.IsEffectivelyVisible);
            var title = card.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "TitleText");
            var titleRight = title.TranslatePoint(new Point(title.Bounds.Width, 0), card)!.Value.X;
            var titleMid = title.TranslatePoint(new Point(0, title.Bounds.Height / 2), card)!.Value.Y;
            var badgeAt = badge.TranslatePoint(default, card)!.Value;
            Assert.InRange(badgeAt.X - titleRight, 3.5, 4.5);
            Assert.InRange(badgeAt.Y + badge.Bounds.Height / 2 - titleMid, -1, 1);
        }
        finally { window.Close(); }
    }
}

using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Noctis.Controls;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-11 (owner: "when i click inside of a playlist there is a flicker"): a cover that waited
/// for its first arrange was loaded from a Loaded post, which runs after the frame is drawn,
/// so every cover of a freshly shown page was drawn empty once and then popped in, cached or
/// not. A cached cover must be up after the first layout pass, before any dispatcher job runs.
/// </summary>
[Collection("ArtworkCache")]
public class CachedImageFirstFrameTests : IDisposable
{
    public CachedImageFirstFrameTests()
    {
        ArtworkCache.DisposeGrace = TimeSpan.Zero;
        ArtworkCache.ClearForTests();
    }

    public void Dispose()
    {
        ArtworkCache.ClearForTests();
        ArtworkCache.DecoderOverride = null;
        ArtworkCache.DisposeGrace = TimeSpan.FromSeconds(2);
    }

    private static string P(string name) => System.IO.Path.Combine("C:\\", "first-frame", name + ".jpg");

    private static Bitmap Make(int width)
        => new WriteableBitmap(new PixelSize(width, width), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);

    /// <summary>Shows a page holding one cover whose art is cached at <paramref name="cachedWidth"/>,
    /// runs ONE layout pass (what the first frame draws) and returns what the cover shows.</summary>
    private static (object? Source, Bitmap Cached) FirstLayout(int cachedWidth, bool clearOnSourceChange, bool pixelExact = false)
    {
        ArtworkCache.DecoderOverride = (_, width) => Make(width);
        var cached = ArtworkCache.LoadAndCache(P("a"), cachedWidth)!;
        var window = new Window { Width = 600, Height = 600 };
        window.Show();
        var image = new CachedImage
        {
            Width = 200, Height = 200, DecodeWidth = 512, SourcePath = P("a"),
            ClearOnSourceChange = clearOnSourceChange, PixelExact = pixelExact,
        };
        window.Content = image; // attach: the load waits for the first arrange
        window.UpdateLayout();
        var shown = image.Source;
        window.Close();
        return (shown, cached);
    }

    [AvaloniaFact]
    public void ListTile_CachedAtItsWidth_IsUpAfterTheFirstLayoutPass()
    {
        var r = FirstLayout(cachedWidth: 256, clearOnSourceChange: true);
        Assert.Same(r.Cached, r.Source);
    }

    [AvaloniaFact]
    public void ListTile_CachedAtAnotherWidth_IsUpAfterTheFirstLayoutPass()
    {
        var r = FirstLayout(cachedWidth: 768, clearOnSourceChange: true);
        Assert.Same(r.Cached, r.Source);
    }

    [AvaloniaFact]
    public void SingleCover_CachedAtItsWidth_IsUpAfterTheFirstLayoutPass()
    {
        var r = FirstLayout(cachedWidth: 256, clearOnSourceChange: false);
        Assert.Same(r.Cached, r.Source);
    }

    [AvaloniaFact]
    public void Uncached_StillLoadsAfterLayout_NotInsideIt()
    {
        var decodes = 0;
        ArtworkCache.DecoderOverride = (_, width) => { decodes++; return Make(width); };
        var window = new Window { Width = 600, Height = 600 };
        window.Show();
        var image = new CachedImage { Width = 200, Height = 200, DecodeWidth = 512, SourcePath = P("cold") };
        window.Content = image;
        window.UpdateLayout();
        Assert.Null(image.Source);
        Assert.Equal(0, decodes);
        window.Close();
    }
}

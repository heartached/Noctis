using System;
using System.IO;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using SkiaSharp;

namespace Noctis.Helpers;

/// <summary>
/// The artist page's background for an artist without a wide picture (owner 12-17, design A, as
/// Apple Music has it): the picture as soft colours behind the whole page. Made once, off the UI
/// thread, as a small bitmap the page stretches over itself: a live blur that large would be
/// computed again with every scrolled frame.
/// </summary>
internal static class ArtistPageBackdrop
{
    internal const int Side = 96;

    /// <summary>On a dark page no point is brighter than this (white text reads at 6.9:1 on it),
    /// on a light page none is darker than <see cref="LightFloor"/>.</summary>
    internal const double DarkCeiling = 90, LightFloor = 212;

    /// <summary>The picture's colours for a dark or a light page, or null where it cannot be read.</summary>
    public static WriteableBitmap? Make(string path, bool dark)
    {
        try
        {
            if (!File.Exists(path)) return null;
            using var source = SKBitmap.Decode(path);
            if (source is not { Width: > 0, Height: > 0 }) return null;
            var pixels = Blur(source);
            Tone(pixels, dark);
            var bitmap = new WriteableBitmap(new PixelSize(Side, Side), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
            using var locked = bitmap.Lock();
            for (var y = 0; y < Side; y++)
                Marshal.Copy(pixels, y * Side * 4, locked.Address + y * locked.RowBytes, Side * 4);
            return bitmap;
        }
        catch (Exception)
        {
            return null; // a broken or locked file: the page keeps its plain colour
        }
    }

    /// <summary>The picture's middle square, blurred over a tenth of its width (BGRA, opaque).</summary>
    private static byte[] Blur(SKBitmap source)
    {
        var info = new SKImageInfo(Side, Side, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var small = new SKBitmap(info);
        var side = Math.Min(source.Width, source.Height);
        using (var image = SKImage.FromBitmap(source))
        using (var canvas = new SKCanvas(small))
        {
            canvas.Clear(SKColors.Black);
            canvas.DrawImage(image, SKRect.Create((source.Width - side) / 2f, (source.Height - side) / 2f, side, side),
                SKRect.Create(Side, Side), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
        }
        using var soft = new SKBitmap(info);
        using (var image = SKImage.FromBitmap(small))
        using (var canvas = new SKCanvas(soft))
        // Clamped: a plain blur fades to black along the edges.
        using (var filter = SKImageFilter.CreateBlur(Side / 10f, Side / 10f, SKShaderTileMode.Clamp))
        using (var paint = new SKPaint { ImageFilter = filter })
            canvas.DrawImage(image, 0, 0, paint);
        var pixels = new byte[Side * Side * 4];
        for (var y = 0; y < Side; y++)
            Marshal.Copy(soft.GetPixels() + y * soft.RowBytes, pixels, y * Side * 4, Side * 4);
        return pixels;
    }

    /// <summary>Darkened as a whole for a dark page (or paled for a light one), by as much as its
    /// brightest (darkest) point needs: the colours keep their differences.</summary>
    internal static void Tone(byte[] bgra, bool dark)
    {
        double most = 0;
        for (var i = 0; i < bgra.Length; i += 4)
            for (var c = 0; c < 3; c++)
                most = Math.Max(most, dark ? bgra[i + c] : 255 - bgra[i + c]);
        var room = dark ? DarkCeiling : 255 - LightFloor;
        var scale = most <= 0 ? 1 : Math.Min(dark ? 0.6 : 0.35, room / most);
        for (var i = 0; i < bgra.Length; i += 4)
        {
            for (var c = 0; c < 3; c++)
                bgra[i + c] = (byte)Math.Round(dark ? bgra[i + c] * scale : 255 - (255 - bgra[i + c]) * scale);
            bgra[i + 3] = 255;
        }
    }
}

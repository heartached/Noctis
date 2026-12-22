using System.Collections.Concurrent;
using Noctis.Helpers;
using SkiaSharp;

namespace Noctis.Services;

/// <summary>A slide's two colours from its artwork (look B, "Cover colours").</summary>
public readonly record struct RecapLook(SKColor Wash, SKColor Deep, SKColor Accent);

/// <summary>
/// Everything the recap painter reads that is expensive to make, made once per story before it
/// plays: the typefaces, the words (<see cref="RecapTexts"/>), every cover and portrait decoded
/// at the size the largest screen needs, and per slide its two colours and its backdrop plate.
/// After the constructor nothing here changes but the small text caches and the pictures made at
/// a screen's size (<see cref="ScreenPictures"/>: the live window's and each export's own), so
/// the live view's render thread and an export can read it at once. Reference counted: the view
/// and each frame in flight hold it; the last release frees the images.
/// </summary>
public sealed class RecapAssets
{
    /// <summary>Longest side a cover is kept at: the largest place one is drawn (the top artist's
    /// photo and the album, 480 stage units: 720 px in a 1920 x 1080 export, 960 at 2560 x 1440).</summary>
    private const int MaxImageSide = 1024;
    /// <summary>Longest side of the cover a slide's colours and backdrop plate are taken from (it
    /// is drawn blurred, so small is enough).</summary>
    private const int BackgroundSide = 360;

    /// <summary>Per cover: the image at its kept size, then halved down to about 100 px (its own
    /// mip levels: Skia rebuilt mipmaps of a raster image on every draw, 13 ms for one cover at
    /// 1080 x 1920).</summary>
    private readonly Dictionary<string, SKImage[]> _images = new(StringComparer.OrdinalIgnoreCase);
    private readonly SKImage?[] _widePlates;
    private readonly RecapLook[] _looks;
    private int _refs = 1;

    public RecapStory Story { get; }
    public RecapTexts Texts { get; }
    public SKTypeface Regular { get; }
    public SKTypeface Medium { get; }
    public SKTypeface SemiBold { get; }
    public SKTypeface Bold { get; }

    /// <summary>Fitted / cut text per (text, size, weight, width): measuring is the costly part of a frame.</summary>
    internal readonly ConcurrentDictionary<(string, float, int, float), string> Fitted = new();
    internal readonly ConcurrentDictionary<(string, float, int, float), List<string>> Wrapped = new();
    internal readonly ConcurrentDictionary<(string, int, float, float), float> FitSizes = new();
    internal readonly ConcurrentDictionary<(string, float, int), float> Widths = new();
    private readonly Dictionary<(float, float, float, float, float), (SKImage, float)> _shadows = new();
    private readonly object _shadowLock = new();

    /// <param name="appAccent">The app's accent: the colour of a slide whose artwork is black and
    /// white or missing.</param>
    /// <param name="texts">The words, made by the caller on the UI thread (they follow the UI language).</param>
    public RecapAssets(RecapStory story, RecapTexts texts, SKColor appAccent)
    {
        Story = story;
        Texts = texts;
        Regular = ShareCardRenderer.ResolveTypeface(SKFontStyleWeight.Normal);
        Medium = ShareCardRenderer.ResolveTypeface(SKFontStyleWeight.Medium);
        SemiBold = ShareCardRenderer.ResolveTypeface(SKFontStyleWeight.SemiBold);
        Bold = ShareCardRenderer.ResolveTypeface(SKFontStyleWeight.Bold);

        foreach (var path in Paths(story))
        {
            if (_images.ContainsKey(path)) continue;
            using var bitmap = Load(path, MaxImageSide);
            if (bitmap != null) _images[path] = Levels(bitmap);
        }

        // The opening's wall: only covers that could be read (a cover whose file is gone made an
        // empty tile with a letter on the hero slide).
        Wall = story.Wall.Where(p => _images.ContainsKey(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        _widePlates = new SKImage?[story.Slides.Count];
        _looks = new RecapLook[story.Slides.Count];
        var byArt = new Dictionary<string, (SKImage? Wide, RecapLook Look)>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < story.Slides.Count; i++)
        {
            var art = story.Slides[i].ArtworkPath;
            if (art != null && byArt.TryGetValue(art, out var done))
            {
                (_widePlates[i], _looks[i]) = (done.Wide, done.Look);
                continue;
            }
            using var small = art != null ? Load(art, BackgroundSide) : null;
            _looks[i] = LookOf(small, art, appAccent);
            _widePlates[i] = WidePlate(small, _looks[i]);
            if (art != null) byArt[art] = (_widePlates[i], _looks[i]);
        }
        Live = new ScreenPictures(this);
        // The colour of each top artist's band and each genre's bar: from its own picture.
        foreach (var path in story.Artists.Select(a => a.ImagePath != null && _images.ContainsKey(a.ImagePath) ? a.ImagePath : a.ArtworkPath)
                     .Concat(story.Genres.Select(g => g.ArtworkPath)))
        {
            if (path == null || _colors.ContainsKey(path) || !_images.TryGetValue(path, out var levels)) continue;
            using var small = SKBitmap.FromImage(levels[^1]);
            _colors[path] = BandColorOf(small, path);
        }
        _wipes = new SKColor[story.Slides.Count];
        for (var i = 0; i < story.Slides.Count; i++)
            _wipes[i] = story.Slides[i].Kind is RecapSlideKind.Opening or RecapSlideKind.End ? SKColors.White : WipeColorOf(_looks[i]);
    }

    /// <summary>The opening's covers that could be read, most played first.</summary>
    public IReadOnlyList<string> Wall { get; }

    private readonly Dictionary<string, SKColor> _colors = new(StringComparer.OrdinalIgnoreCase);
    private readonly SKColor[] _wipes;

    /// <summary>Neutral band: a picture in black and white, or none.</summary>
    internal static readonly SKColor NeutralBand = new(0x3B, 0x3B, 0x40);

    /// <summary>The colour a top artist's band or a genre's bar takes from its picture (dark enough
    /// for white type); neutral grey without one.</summary>
    public SKColor BandColor(string? path) => path != null && _colors.TryGetValue(path, out var c) ? c : NeutralBand;

    /// <summary>The colour the change into slide <paramref name="slide"/> sweeps in with: a clear
    /// mid tone of its own colour (white into the opening and the summary).</summary>
    public SKColor WipeColor(int slide) => slide >= 0 && slide < _wipes.Length ? _wipes[slide] : SKColors.White;

    /// <summary>The vibrant colour of a picture at a third of full lightness (the mockup's band
    /// colours, #2f5673, #5a3f33: white type reads on them); a grey picture gives the neutral band.</summary>
    internal static SKColor BandColorOf(SKBitmap? art, string? path)
    {
        if (art == null || (path != null && ArtworkVibrantColor.GetAccentHex(path) == null)) return NeutralBand;
        ArtworkVibrantColor.Derive(art).ToHsl(out var h, out var sat, out _);
        sat /= 100f;
        if (sat < 0.12f) return NeutralBand;
        return SKColor.FromHsl(h, Math.Clamp(sat, 0.35f, 0.7f) * 100f, 31f);
    }

    internal static SKColor WipeColorOf(RecapLook look)
    {
        look.Wash.ToHsl(out var h, out var sat, out _);
        sat /= 100f;
        return sat < 0.1f ? new SKColor(0xE9, 0xE9, 0xEE) : SKColor.FromHsl(h, Math.Clamp(sat, 0.45f, 0.75f) * 100f, 52f);
    }

    /// <summary>A slide's backdrop plate (see <see cref="WidePlate"/>).</summary>
    public SKImage? WideBackground(int slide) => slide >= 0 && slide < _widePlates.Length ? _widePlates[slide] : null;

    /// <summary>The decoded image of a cover or portrait; null when it has none or it can't be read.</summary>
    public SKImage? Image(string? path) => path != null && _images.TryGetValue(path, out var img) ? img[0] : null;

    /// <summary>The smallest level of the cover still at least <paramref name="pixels"/> on its
    /// longer side (drawn with plain bilinear sampling, at most 2 : 1 down).</summary>
    public SKImage? Image(string? path, float pixels)
    {
        if (path == null || !_images.TryGetValue(path, out var levels)) return null;
        for (var i = levels.Length - 1; i > 0; i--)
            if (Math.Max(levels[i].Width, levels[i].Height) >= pixels) return levels[i];
        return levels[0];
    }

    private static SKImage[] Levels(SKBitmap bitmap)
    {
        // In the screen's own pixel format (a decoder may give RGBA): a cover in another format
        // cost a conversion per pixel at every draw (12-20: a 480 cover's strips at 2560 x 1440).
        if (bitmap.ColorType != SKColorType.Bgra8888)
        {
            var copy = bitmap.Copy(SKColorType.Bgra8888);
            if (copy != null)
            {
                var levelsOfCopy = Levels(copy);
                copy.Dispose();
                return levelsOfCopy;
            }
        }
        var levels = new List<SKImage> { SKImage.FromBitmap(bitmap) };
        var w = bitmap.Width;
        var h = bitmap.Height;
        var source = bitmap;
        while (Math.Max(w, h) > 200)
        {
            w = Math.Max(1, w / 2);
            h = Math.Max(1, h / 2);
            // The screen's own pixel format: drawing another one costs a conversion per pixel.
            var next = source.Resize(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None));
            if (next == null) break;
            levels.Add(SKImage.FromBitmap(next));
            if (!ReferenceEquals(source, bitmap)) source.Dispose();
            source = next;
        }
        if (!ReferenceEquals(source, bitmap)) source.Dispose();
        return levels.ToArray();
    }

    public RecapLook Look(int slide) => slide >= 0 && slide < _looks.Length ? _looks[slide] : default;

    public SKTypeface Face(int weight) => weight switch
    {
        >= 700 => Bold,
        >= 600 => SemiBold,
        >= 500 => Medium,
        _ => Regular,
    };

    /// <summary>Every image the story's slides draw.</summary>
    private static IEnumerable<string> Paths(RecapStory s)
    {
        var all = new List<string?>();
        all.AddRange(s.Slides.Select(x => x.ArtworkPath));
        all.AddRange(s.Wall);
        all.Add(s.FirstSong?.ArtworkPath);
        all.AddRange(s.Songs.Select(x => x.ArtworkPath));
        all.AddRange(s.Genres.Select(x => x.ArtworkPath));
        foreach (var a in s.Artists) { all.Add(a.ImagePath); all.Add(a.ArtworkPath); }
        all.Add(s.Album?.ArtworkPath);
        all.Add(s.HiRes?.ArtworkPath);
        return all.Where(p => !string.IsNullOrEmpty(p)).Select(p => p!);
    }

    private static SKBitmap? Load(string path, int side)
    {
        try
        {
            var decoded = SkiaArtworkDecoder.DecodeSubsampled(path, side * 2);
            if (decoded == null) return null;
            var longest = Math.Max(decoded.Width, decoded.Height);
            if (longest <= side) return decoded;
            using (decoded)
            {
                var k = side / (float)longest;
                var info = new SKImageInfo(Math.Max(1, (int)Math.Round(decoded.Width * k)), Math.Max(1, (int)Math.Round(decoded.Height * k)),
                    SKColorType.Bgra8888, SKAlphaType.Premul);
                return decoded.Resize(info, new SKSamplingOptions(SKCubicResampler.Mitchell));
            }
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// The slide's colours: the wash and the deep tone from the cover's vibrant colour (the share
    /// card's and "accent follows album art"'s sampling, <see cref="ArtworkVibrantColor"/>), the
    /// accent from its second colour (<see cref="DominantColorExtractor"/>'s palette). A black and
    /// white (or missing) cover takes the app's accent mixed with its darkest tone instead.
    /// </summary>
    internal static RecapLook LookOf(SKBitmap? art, string? path, SKColor appAccent)
    {
        float h, s, h2, s2;
        var (darkest, second) = Palette(art);
        var grey = art == null || (path != null && ArtworkVibrantColor.GetAccentHex(path) == null);
        if (grey)
        {
            var mixed = Mix(appAccent, darkest, 0.5f);
            mixed.ToHsl(out h, out s, out _);
            appAccent.ToHsl(out h2, out s2, out _);
            s /= 100f; s2 /= 100f;
        }
        else
        {
            ArtworkVibrantColor.Derive(art).ToHsl(out h, out s, out _);
            second.ToHsl(out h2, out s2, out _);
            s /= 100f; s2 /= 100f;
            if (s2 <= 0.15f) { h2 = h; s2 = Math.Max(s2, s * 0.6f); }
        }
        var wash = SKColor.FromHsl(h, Math.Min(s, 0.62f) * 100f, 25f);
        var deep = SKColor.FromHsl(h, Math.Min(s, 0.55f) * 100f, 10f);
        var accent = SKColor.FromHsl(h2, (s2 > 0.15f ? Math.Max(s2, 0.6f) : s2) * 100f, 76f);
        return new RecapLook(wash, deep, accent);
    }

    /// <summary>The cover's darker and lighter colour (two-means over a 50 x 50 sample).</summary>
    private static (SKColor Dark, SKColor Light) Palette(SKBitmap? art)
    {
        if (art == null) return (new SKColor(0x10, 0x10, 0x12), new SKColor(0x3A, 0x1C, 0x71));
        const int n = 50;
        using var sample = art.Resize(new SKImageInfo(n, n, SKColorType.Bgra8888, SKAlphaType.Premul), new SKSamplingOptions(SKFilterMode.Linear));
        if (sample == null) return (new SKColor(0x10, 0x10, 0x12), new SKColor(0x3A, 0x1C, 0x71));
        var (dark, light) = DominantColorExtractor.PaletteFromPixels(sample.Bytes, n, n, sample.RowBytes);
        return (new SKColor(dark.R, dark.G, dark.B), new SKColor(light.R, light.G, light.B));
    }

    private static SKColor Mix(SKColor a, SKColor b, float t) => new(
        (byte)(a.Red + (b.Red - a.Red) * t), (byte)(a.Green + (b.Green - a.Green) * t), (byte)(a.Blue + (b.Blue - a.Blue) * t));

    /// <summary>Size of a wide backdrop: 16:9 with a tenth more each way for the slow drift.</summary>
    internal const int WidePlateWidth = 352, WidePlateHeight = 198;

    /// <summary>
    /// The slide's backdrop, made once: the cover blurred over the whole 16:9 plate (as the
    /// mockup's CSS: saturation 1.35, brightness 0.72), the slide's wash over
    /// it deepening to the bottom, and a soft dark edge so the type in the middle reads. Without a
    /// cover, the same wash and edge over the slide's deep colour. Small: drawn stretched to the
    /// screen, a blur has no detail to lose, and one image is a frame's whole backdrop cost.
    /// </summary>
    private static SKImage WidePlate(SKBitmap? art, RecapLook look)
    {
        const int w = WidePlateWidth, h = WidePlateHeight;
        var info = new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        var canvas = surface.Canvas;
        canvas.Clear(art != null ? new SKColor(0x11, 0x11, 0x11) : look.Deep.WithAlpha(255));
        if (art != null)
        {
            var dest = new SKRect(-0.15f * w, -0.3f * h, 1.15f * w, 1.3f * h);
            var src = CoverSource(art.Width, art.Height, dest.Width / dest.Height, 0.5f, 0.5f);
            using var image = SKImage.FromBitmap(art);
            using var blur = SKImageFilter.CreateBlur(w * 0.06f, w * 0.06f, SKShaderTileMode.Clamp);
            using var colors = SKColorFilter.CreateColorMatrix(SaturateBrightness(1.35f, 0.72f));
            using var paint = new SKPaint { ImageFilter = blur, ColorFilter = colors, IsAntialias = true };
            canvas.DrawImage(image, src, dest, new SKSamplingOptions(SKFilterMode.Linear), paint);
        }
        using (var wash = SKShader.CreateLinearGradient(new SKPoint(0, 0), new SKPoint(0, h),
            new[] { look.Wash.WithAlpha(120), look.Wash.WithAlpha(120), look.Deep.WithAlpha(235) }, new[] { 0f, 0.35f, 1f }, SKShaderTileMode.Clamp))
        using (var washPaint = new SKPaint { Shader = wash })
            canvas.DrawRect(0, 0, w, h, washPaint);
        using (var edge = SKShader.CreateRadialGradient(new SKPoint(w / 2f, h * 0.45f), w * 0.62f,
            new[] { new SKColor(0, 0, 0, 0), new SKColor(0, 0, 0, 0), new SKColor(0, 0, 0, 120) }, new[] { 0f, 0.55f, 1f }, SKShaderTileMode.Clamp))
        using (var edgePaint = new SKPaint { Shader = edge })
            canvas.DrawRect(0, 0, w, h, edgePaint);
        return surface.Snapshot();
    }

    /// <summary>How much larger than the screen a screen-sized backdrop is made (the room it pans in).</summary>
    internal const float ScreenOverscan = 1.05f;

    /// <summary>The live window's pictures made at its screen size (freed with the assets).</summary>
    public ScreenPictures Live { get; }

    /// <summary>A new, empty set of pictures for an export at its own size; the export disposes it
    /// when done. The live window's set (<see cref="Live"/>) is never touched by it.</summary>
    public ScreenPictures NewPictures() => new(this);

    /// <summary>
    /// The pictures made once at one screen's pixel size and copied 1 : 1 by a frame: the slides'
    /// backdrops, the opening's cover rows, the top artists' running names. Each keeps only its
    /// own size, so the live window and an export at another size (a save at 1920 x 1080 while
    /// the story is on a 2560 x 1440 screen) each have their own: an export never frees the
    /// window's copies under its render thread nor makes it build them again (a stutter after
    /// every save). Thread-safe; the images it hands out stay valid until it is disposed.
    /// </summary>
    public sealed class ScreenPictures : IDisposable
    {
        private readonly RecapAssets _a;
        private readonly object _screenLock = new();
        private readonly Dictionary<(int Slide, int W, int H), SKImage> _screens = new();
        private readonly HashSet<(int Slide, int W, int H)> _building = new();
        private readonly object _rowLock = new();
        private readonly Dictionary<(int Row, int Scale, int From, int To), SKImage> _rows = new();
        private readonly object _runLock = new();
        private readonly Dictionary<(string Text, int Scale), SKImage> _runs = new();
        private volatile bool _closed;

        internal ScreenPictures(RecapAssets assets) => _a = assets;

        /// <summary>How many pictures it holds now (tests).</summary>
        internal int Count
        {
            get
            {
                lock (_screenLock) lock (_rowLock) lock (_runLock) return _screens.Count + _rows.Count + _runs.Count;
            }
        }

        /// <summary>Every picture it holds now (tests).</summary>
        internal List<SKImage> Snapshot()
        {
            lock (_screenLock) lock (_rowLock) lock (_runLock)
                return _screens.Values.Concat(_rows.Values).Concat(_runs.Values).ToList();
        }

        /// <summary>
        /// Slide <paramref name="slide"/>'s backdrop already scaled to a <paramref name="w"/> x
        /// <paramref name="h"/> device-pixel screen plus <see cref="ScreenOverscan"/>, so a frame
        /// copies it 1 : 1 instead of stretching a small image over millions of pixels (that stretch
        /// was about 30 ms of a 2560 x 1440 raster frame). Made on first use; the next slide's is
        /// made ahead on the thread pool (<paramref name="next"/>). Only the slides in
        /// <paramref name="keep"/> stay cached (a few screens' worth of memory at most).
        /// </summary>
        internal SKImage? ScreenBackdrop(int slide, int w, int h, int next, IReadOnlyCollection<int> keep)
        {
            if (_closed || w <= 0 || h <= 0 || _a.ScreenSource(slide) == null) return null;
            var key = (slide, w, h);
            SKImage? made;
            lock (_screenLock)
            {
                if (!_screens.TryGetValue(key, out made))
                {
                    made = _a.MakeScreen(slide, w, h);
                    if (made != null) _screens[key] = made;
                }
                foreach (var old in _screens.Keys.Where(k => k.W != w || k.H != h || !keep.Contains(k.Slide)).ToList())
                {
                    _screens[old].Dispose();
                    _screens.Remove(old);
                }
                var nextKey = (next, w, h);
                if (next >= 0 && next < _a.Story.Slides.Count && !_screens.ContainsKey(nextKey) && _a.ScreenSource(next) != null && _building.Add(nextKey))
                {
                    if (!_a.TryRetain()) _building.Remove(nextKey);
                    else Task.Run(() =>
                    {
                        // Held while it draws: the last holder letting go frees the images it reads.
                        try
                        {
                            var ahead = _a.MakeScreen(next, w, h);
                            lock (_screenLock)
                            {
                                _building.Remove(nextKey);
                                if (ahead == null) return;
                                if (_closed || _screens.ContainsKey(nextKey)) { ahead.Dispose(); return; }
                                _screens[nextKey] = ahead;
                            }
                        }
                        finally { _a.Release(); }
                    });
                }
            }
            return made;
        }

        /// <summary>
        /// Row <paramref name="row"/> of the opening as one image at the screen's pixel size: the
        /// covers from stage x <paramref name="fromU"/> to <paramref name="toU"/> (cover k of the
        /// row sits at k x step), dimmed, made once per screen and copied 1 : 1 by a frame (sliding
        /// a strip costs one copy; fifteen covers drawn and dimmed per frame cost several). Null
        /// without covers.
        /// </summary>
        internal SKImage? OpeningRow(int row, float pxPerUnit, int fromU, int toU)
        {
            if (_closed || _a.Wall.Count == 0 || pxPerUnit <= 0 || toU <= fromU || !_a.IsAlive) return null;
            var key = (row, (int)Math.Round(pxPerUnit * 1000), fromU, toU);
            lock (_rowLock)
            {
                if (_rows.TryGetValue(key, out var done)) return done;
                // Another screen's copies of this row go (each row reaches its own stretch of the stage).
                foreach (var old in _rows.Keys.Where(k => k.Scale != key.Item2 || (k.Row == row && (k.From != fromU || k.To != toU))).ToList())
                {
                    _rows[old].Dispose();
                    _rows.Remove(old);
                }
                var made = _a.MakeRow(row, pxPerUnit, fromU, toU);
                if (made != null) _rows[key] = made;
                return made;
            }
        }

        /// <summary>
        /// A top artist's name as the band's faint running type (bold, white at 20 %), drawn once at
        /// the screen's pixel size: a frame copies it a few times along the band instead of drawing
        /// five lines of 74-unit type (several ms at 2560 x 1440).
        /// </summary>
        internal SKImage? RunImage(string text, float size, float pxPerUnit)
        {
            if (_closed || string.IsNullOrEmpty(text) || pxPerUnit <= 0 || !_a.IsAlive) return null;
            var key = (text, (int)Math.Round(pxPerUnit * 1000));
            lock (_runLock)
            {
                if (_runs.TryGetValue(key, out var done)) return done;
                foreach (var old in _runs.Keys.Where(k => k.Scale != key.Item2).ToList())
                {
                    _runs[old].Dispose();
                    _runs.Remove(old);
                }
                var made = _a.MakeRun(text, size, pxPerUnit);
                if (made != null) _runs[key] = made;
                return made;
            }
        }

        public void Dispose()
        {
            _closed = true;
            lock (_screenLock)
            {
                foreach (var img in _screens.Values) img.Dispose();
                _screens.Clear();
            }
            lock (_rowLock)
            {
                foreach (var img in _rows.Values) img.Dispose();
                _rows.Clear();
            }
            lock (_runLock)
            {
                foreach (var img in _runs.Values) img.Dispose();
                _runs.Clear();
            }
        }
    }

    /// <summary>The image a slide's backdrop is made from: its plate.</summary>
    internal SKImage? ScreenSource(int slide) => WideBackground(slide);

    /// <summary>The size a screen-sized backdrop is made at for a w x h screen.</summary>
    internal static (int W, int H) ScreenSize(int w, int h) => ((int)Math.Ceiling(w * ScreenOverscan), (int)Math.Ceiling(h * ScreenOverscan));

    private SKImage? MakeScreen(int slide, int w, int h)
    {
        var source = ScreenSource(slide);
        if (source == null || !IsAlive) return null;
        var (sw, sh) = ScreenSize(w, h);
        using var surface = SKSurface.Create(new SKImageInfo(sw, sh, SKColorType.Bgra8888, SKAlphaType.Premul));
        if (surface == null) return null;
        var src = CoverSource(source.Width, source.Height, sw / (float)sh, 0.5f, 0.5f);
        surface.Canvas.DrawImage(source, src, new SKRect(0, 0, sw, sh), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None), null);
        return surface.Snapshot();
    }

    /// <summary>
    /// Which cover sits at place <paramref name="k"/> of opening row <paramref name="row"/>. The
    /// first and third rows drift the same way at the same speed, so the third runs half the wall
    /// on: the two never show one cover in one column. The middle row drifts the other way and
    /// runs the covers in reverse. (Seen live 12-20: with ten covers a fixed five-cover step per
    /// row, added to the middle row's five-cover start, put the same covers in two rows.)
    /// </summary>
    internal static int OpeningCoverIndex(int row, int k, int count)
    {
        if (count <= 0) return 0;
        var i = row switch
        {
            1 => count - 1 - k,
            2 => k + Math.Max(1, count / 2),
            _ => k,
        };
        return ((i % count) + count) % count;
    }

    /// <summary>An opening row's image (<see cref="ScreenPictures.OpeningRow"/>): covers of
    /// <see cref="RecapPainter.OpeningTile"/> stage units, <see cref="RecapPainter.OpeningGap"/>
    /// apart, rounded 16, dimmed to 42 % (the mockup's brightness(.42) saturate(1.05)).</summary>
    private SKImage? MakeRow(int row, float pxPerUnit, int fromU, int toU)
    {
        const float tile = RecapPainter.OpeningTile, step = RecapPainter.OpeningTile + RecapPainter.OpeningGap;
        var w = (int)Math.Ceiling((toU - fromU) * pxPerUnit);
        var h = (int)Math.Ceiling(tile * pxPerUnit);
        using var surface = SKSurface.Create(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul));
        if (surface == null) return null;
        var canvas = surface.Canvas;
        canvas.Clear(SKColors.Transparent);
        canvas.Scale(pxPerUnit);
        canvas.Translate(-fromU, 0);
        using var paint = new SKPaint { IsAntialias = true };
        var sampling = new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None);
        using var dim = SKColorFilter.CreateColorMatrix(SaturateBrightness(1.05f, 0.42f));
        paint.ColorFilter = dim;
        for (var k = (int)Math.Floor(fromU / step); k * step < toU; k++)
        {
            var path = Wall[OpeningCoverIndex(row, k, Wall.Count)];
            var image = Image(path, tile * pxPerUnit);
            if (image == null) continue;
            var r = SKRect.Create(k * step, 0, tile, tile);
            var src = CoverSource(image.Width, image.Height, 1, 0.5f, 0.5f);
            var m = SKMatrix.CreateScaleTranslation(tile / src.Width, tile / src.Height, r.Left - src.Left * tile / src.Width, r.Top - src.Top * tile / src.Height);
            using var shader = image.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, sampling, m);
            paint.Shader = shader;
            canvas.DrawRoundRect(r, 16, 16, paint);
            paint.Shader = null;
        }
        return surface.Snapshot();
    }

    /// <summary>A running name's image (<see cref="ScreenPictures.RunImage"/>).</summary>
    private SKImage? MakeRun(string text, float size, float pxPerUnit)
    {
        using var paint = new SKPaint { IsAntialias = true, Typeface = Bold, TextSize = size * pxPerUnit, Color = new SKColor(255, 255, 255, 51) };
        var w = (int)Math.Ceiling(ShareCardRenderer.MeasureTextFallback(paint, text)) + 2;
        var h = (int)Math.Ceiling(size * 1.21f * pxPerUnit);
        using var surface = SKSurface.Create(new SKImageInfo(Math.Max(1, w), Math.Max(1, h), SKColorType.Bgra8888, SKAlphaType.Premul));
        if (surface == null) return null;
        surface.Canvas.Clear(SKColors.Transparent);
        ShareCardRenderer.DrawTextFallback(surface.Canvas, text, 1, 0.97f * size * pxPerUnit, paint);
        return surface.Snapshot();
    }

    /// <summary>A cover decoded at the size a slide's colours and backdrop are taken from (Home's
    /// story card takes its colours from the same pixels); null when it can't be read.</summary>
    internal static SKBitmap? LoadForLook(string path) => Load(path, BackgroundSide);

    /// <summary>
    /// Home's story card backdrop (hint V1's CSS): the cover over-filling a <paramref name="w"/> x
    /// <paramref name="h"/> box (a tenth wider each side, 70 % taller above and below), blurred 44 px
    /// at the card's <paramref name="cardHeight"/>, saturation 1.35, brightness 0.72. Made once.
    /// </summary>
    internal static SKImage CardBackdrop(SKBitmap art, int w, int h, float cardHeight)
    {
        var k = h / cardHeight;
        var info = new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        var canvas = surface.Canvas;
        canvas.Clear(new SKColor(0x11, 0x11, 0x11));
        var dest = new SKRect(-0.1f * w, -0.7f * h, 1.1f * w, 1.7f * h);
        var src = CoverSource(art.Width, art.Height, dest.Width / dest.Height, 0.5f, 0.5f);
        using var image = SKImage.FromBitmap(art);
        using var blur = SKImageFilter.CreateBlur(44f * k, 44f * k, SKShaderTileMode.Clamp);
        using var colors = SKColorFilter.CreateColorMatrix(SaturateBrightness(1.35f, 0.72f));
        using var paint = new SKPaint { ImageFilter = blur, ColorFilter = colors, IsAntialias = true };
        canvas.DrawImage(image, src, dest, new SKSamplingOptions(SKFilterMode.Linear), paint);
        return surface.Snapshot();
    }

    /// <summary>
    /// The blurred shadow of a rounded w x h box (story units), made once per shape at 1.5 px per
    /// unit, with the margin the blur spreads into. Drawn stretched: a blur has no detail to lose.
    /// </summary>
    /// <param name="hollowDy">Not null: the box itself (moved up by it, where it sits over its
    /// shadow) cut out of the sprite, for a see-through box.</param>
    internal (SKImage Image, float Pad) ShadowSprite(float w, float h, float radius, float blur, float? hollowDy = null)
    {
        var key = (w, h, radius, blur, hollowDy ?? float.NaN);
        lock (_shadowLock)
        {
            if (_shadows.TryGetValue(key, out var done)) return done;
            const float k = 1.5f;
            var pad = blur * 1.2f;
            var info = new SKImageInfo((int)Math.Ceiling((w + 2 * pad) * k), (int)Math.Ceiling((h + 2 * pad) * k), SKColorType.Bgra8888, SKAlphaType.Premul);
            using var surface = SKSurface.Create(info);
            surface.Canvas.Clear(SKColors.Transparent);
            surface.Canvas.Scale(info.Width / (w + 2 * pad), info.Height / (h + 2 * pad));
            using var mask = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, blur / 2f);
            using var paint = new SKPaint { IsAntialias = true, Color = SKColors.Black, MaskFilter = mask };
            surface.Canvas.DrawRoundRect(new SKRect(pad, pad, pad + w, pad + h), radius, radius, paint);
            if (hollowDy is { } dy)
            {
                using var cut = new SKPaint { IsAntialias = true, BlendMode = SKBlendMode.Clear };
                surface.Canvas.DrawRoundRect(new SKRect(pad, pad - dy, pad + w, pad + h - dy), radius, radius, cut);
            }
            var made = (surface.Snapshot(), pad);
            _shadows[key] = made;
            return made;
        }
    }

    /// <summary>CSS saturate(s) then brightness(b) as one colour matrix.</summary>
    private static float[] SaturateBrightness(float s, float b)
    {
        const float r = 0.213f, g = 0.715f, bl = 0.072f;
        return new[]
        {
            (r + (1 - r) * s) * b, (g - g * s) * b, (bl - bl * s) * b, 0, 0,
            (r - r * s) * b, (g + (1 - g) * s) * b, (bl - bl * s) * b, 0, 0,
            (r - r * s) * b, (g - g * s) * b, (bl + (1 - bl) * s) * b, 0, 0,
            0, 0, 0, 1, 0,
        };
    }

    /// <summary>The part of a w x h image that fills a box of <paramref name="aspect"/> (object-fit:
    /// cover), placed by <paramref name="fx"/> / <paramref name="fy"/> (object-position).</summary>
    internal static SKRect CoverSource(float w, float h, float aspect, float fx, float fy)
    {
        if (w / h > aspect)
        {
            var cw = h * aspect;
            var x = (w - cw) * fx;
            return new SKRect(x, 0, x + cw, h);
        }
        var ch = w / aspect;
        var y = (h - ch) * fy;
        return new SKRect(0, y, w, y + ch);
    }

    /// <summary>Adds a holder. False when the assets were already freed.</summary>
    public bool TryRetain()
    {
        while (true)
        {
            var current = Volatile.Read(ref _refs);
            if (current <= 0) return false;
            if (Interlocked.CompareExchange(ref _refs, current + 1, current) == current) return true;
        }
    }

    /// <summary>Drops a holder; the last one out frees the images.</summary>
    public void Release()
    {
        if (Interlocked.Decrement(ref _refs) != 0) return;
        foreach (var levels in _images.Values)
            foreach (var img in levels) img.Dispose();
        _images.Clear();
        Live.Dispose();
        foreach (var bg in _widePlates.Distinct()) bg?.Dispose();
        lock (_shadowLock)
        {
            foreach (var (img, _) in _shadows.Values) img.Dispose();
            _shadows.Clear();
        }
        Regular.Dispose();
        Medium.Dispose();
        SemiBold.Dispose();
        Bold.Dispose();
    }

    public bool IsAlive => Volatile.Read(ref _refs) > 0;
}

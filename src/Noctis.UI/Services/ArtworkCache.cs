using System.Collections.Concurrent;
using Avalonia.Media.Imaging;

namespace Noctis.Services;

/// <summary>
/// Thread-safe LRU bitmap cache shared across the application.
/// Uses ConcurrentDictionary for lock-free reads on cache hits.
/// Decodes artwork at thumbnail size (512px) to balance sharpness and memory.
///
/// Lifetime: decoded pixels live in native Skia memory the GC cannot see, so an
/// evicted bitmap that nobody disposes stays resident until its finalizer happens to
/// run — under a fast grid scroll that put the real footprint far above the byte
/// budget. Holders that keep a bitmap on screen (<see cref="Noctis.Controls.CachedImage"/>,
/// the player's current cover) therefore <see cref="Acquire"/> it and
/// <see cref="Release"/> it when they let go; an evicted or invalidated entry is
/// disposed as soon as its last holder releases it (or right away when it has none),
/// after a short grace period that covers a TryGet racing an eviction.
/// </summary>
public static class ArtworkCache
{
    /// <summary>
    /// Whether decoded covers register their native size with GC.AddMemoryPressure. Off (12-14):
    /// once the pressure registered passes the runtime's budget, every AddMemoryPressure call starts a
    /// gen2 collection on the calling thread (a background one while music plays), and a song change
    /// decodes the new cover at several sizes: 4-5 background gen2s per song change in the app's log,
    /// pauses the audio render thread felt (GaplessEngine.RenderStall gcPauseMs). They could never
    /// free a cover: the cache disposes every bitmap it owns itself (TryDispose), so nothing waits for
    /// a finalizer (SongChangeGcRequestTests has the numbers). The phone turned it off at 11-05 for
    /// the same reason (on Android each forced collection made ART run an explicit GC on the UI
    /// thread). Read per entry when it is added, so flipping it never unbalances Add/Remove.
    /// </summary>
    public static bool UseMemoryPressure { get; set; }

    private sealed class CacheEntry
    {
        public readonly Bitmap Bitmap;
        public readonly string Key;
        public readonly string Path;
        public readonly int Width;
        public readonly long Bytes; // approximate decoded size (W*H*4)
        public long LastAccess; // atomic via Interlocked
        public int Refs; // live holders, atomic via Interlocked
        public int State; // 0 = cached, 1 = removed from the cache, 2 = disposed
        public bool Pressured; // GC.AddMemoryPressure was called for Bytes (undo it once, on dispose)

        public CacheEntry(string key, string path, int width, Bitmap bitmap, long accessCounter)
        {
            Key = key;
            Path = path;
            Width = width;
            Bitmap = bitmap;
            LastAccess = accessCounter;
            try
            {
                var px = bitmap.PixelSize;
                Bytes = Math.Max(1L, (long)px.Width * px.Height * 4);
            }
            catch { Bytes = 1L; }
        }
    }

    private static readonly ConcurrentDictionary<string, CacheEntry> Cache =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Every live entry (cached or evicted-but-held) by its bitmap, for Acquire/Release.</summary>
    private static readonly ConcurrentDictionary<Bitmap, CacheEntry> EntryByBitmap =
        new(ReferenceEqualityComparer.Instance);

    private static long _accessCounter;
    private static long _totalBytes; // atomic via Interlocked — approximate resident size
    private static int _evictLock; // 0 = free, 1 = held — used with Monitor.TryEnter pattern via Interlocked

    // Bound the cache by resident bytes (the dominant cost on large libraries:
    // a 512px RGBA bitmap is ~1 MB, so an entry-count cap alone let the cache
    // grow to >1 GB during a full grid scroll). Keep a generous entry-count
    // backstop as well. 128 MB holds ~200 album tiles decoded for a 2x display
    // (384px, 0.6 MB each) — several screens of the grid — now that controls ask
    // for the size they draw at instead of a fixed 768.
    private const int MaxCacheSize = 2000;
    private const long DefaultMaxCacheBytes = 128L * 1024 * 1024;
    private const int DecodeWidth = 512;

    /// <summary>Resident-byte budget. Internal so tests can shrink it.</summary>
    internal static long MaxCacheBytes { get; set; } = DefaultMaxCacheBytes;

    /// <summary>Grace period before an unreferenced evicted bitmap is disposed. Internal for tests.</summary>
    internal static TimeSpan DisposeGrace { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Test seam: replaces the file decode. Receives (path, decodeWidth) and returns the
    /// bitmap to cache, or null. Production leaves it null.
    /// </summary>
    internal static Func<string, int, Bitmap?>? DecoderOverride { get; set; }

    /// <summary>Approximate resident bytes currently held by the cache (diagnostic).</summary>
    internal static long ResidentBytes => Interlocked.Read(ref _totalBytes);

    private static long _pressureBytes;
    /// <summary>Test seam: memory pressure currently registered with the GC by this cache.</summary>
    internal static long PressureBytes => Interlocked.Read(ref _pressureBytes);

    /// <summary>Number of cached bitmaps currently resident (diagnostic).</summary>
    internal static int Count => Cache.Count;

    /// <summary>Bitmaps alive anywhere (cached or evicted-but-held). Internal for tests.</summary>
    internal static int LiveBitmapCount => EntryByBitmap.Count;

    /// <summary>
    /// Decode-width buckets. Requests round UP to the next bucket so surfaces that draw
    /// at similar sizes share one decode instead of each keying its own copy.
    /// </summary>
    private static readonly int[] Buckets = { 128, 256, 384, 512, 768, 1024, 1280, 2048 };

    /// <summary>
    /// Ceiling of an exact (unbucketed) request: a single cover drawn 1:1 at its device
    /// pixels (<see cref="Noctis.Controls.CachedImage.PixelExact"/>). The decode never
    /// exceeds the source's own width either.
    /// </summary>
    public const int MaxExactWidth = 4096;

    /// <summary>
    /// Returns a cached bitmap if available, or null on cache miss. No I/O performed.
    /// Lock-free on the hot path.
    /// </summary>
    public static Bitmap? TryGet(string path)
        => TryGet(path, DecodeWidth);

    public static Bitmap? TryGet(string path, int decodeWidth)
        => TryGet(path, decodeWidth, exact: false);

    /// <summary>
    /// As <see cref="TryGet(string,int)"/>; <paramref name="exact"/> keys the request at
    /// <paramref name="decodeWidth"/> itself instead of rounding it up to its bucket.
    /// </summary>
    public static Bitmap? TryGet(string path, int decodeWidth, bool exact)
    {
        var key = BuildKey(path, decodeWidth, exact);
        if (Cache.TryGetValue(key, out var entry))
        {
            Touch(entry);
            return entry.Bitmap;
        }
        return null;
    }

    /// <summary>
    /// Cross-width fallback: returns a cached bitmap for this path decoded at ANY width,
    /// or null when no width bucket holds it. No I/O, lock-free. Lets a surface whose
    /// exact bucket missed (e.g. a 128px playlist thumb when only the 768px album-grid
    /// decode exists) paint correct pixels immediately instead of blanking while the
    /// exact-width decode runs. Preference: smallest cached width ≥ requested (sharp
    /// downscale), else the largest cached width (least-blurry upscale).
    /// </summary>
    public static Bitmap? TryGetAnyWidth(string path, int decodeWidth)
        => TryGetAnyWidth(path, decodeWidth, out _);

    /// <summary>
    /// As <see cref="TryGetAnyWidth(string,int)"/>, and reports whether the returned bitmap
    /// is good enough to keep: at least the requested width and no more than twice it.
    /// A control that gets a "sufficient" bitmap skips its own decode, so one cover no
    /// longer ends up resident once per surface that shows it.
    /// </summary>
    public static Bitmap? TryGetAnyWidth(string path, int decodeWidth, out bool sufficient)
        => TryGetAnyWidth(path, decodeWidth, out sufficient, exact: false);

    /// <summary>
    /// As <see cref="TryGetAnyWidth(string,int,out bool)"/>. An <paramref name="exact"/>
    /// request is never "sufficient": any other width would be resampled on screen, which
    /// is what an exact request is for avoiding. It still gets a bitmap to paint meanwhile.
    /// </summary>
    public static Bitmap? TryGetAnyWidth(string path, int decodeWidth, out bool sufficient, bool exact)
    {
        sufficient = false;
        var requested = KeyWidth(decodeWidth, exact);
        CacheEntry? atLeast = null, below = null;
        int atLeastWidth = int.MaxValue, belowWidth = -1;
        foreach (var width in _observedWidths.Keys)
        {
            if (width == requested || !Cache.TryGetValue($"{width}|{path}", out var entry))
                continue;
            if (width >= requested)
            {
                if (width < atLeastWidth) { atLeastWidth = width; atLeast = entry; }
            }
            else if (width > belowWidth)
            {
                belowWidth = width; below = entry;
            }
        }

        var chosen = atLeast ?? below;
        if (chosen == null)
            return null;
        sufficient = !exact && chosen == atLeast && atLeastWidth <= requested * 2;
        Touch(chosen);
        return chosen.Bitmap;
    }

    /// <summary>
    /// Stamps the entry with the current global access counter. Entries created later
    /// start with a much larger counter value, so merely incrementing an entry's own
    /// stamp by 1 per hit left old-but-hot entries (the on-screen art) sorting older
    /// than fresh one-shot decodes — the LRU evicted exactly the wrong bitmaps.
    /// </summary>
    private static void Touch(CacheEntry entry)
        => Interlocked.Exchange(ref entry.LastAccess, Interlocked.Increment(ref _accessCounter));

    /// <summary>
    /// Registers a live holder of a cache bitmap. Pair with <see cref="Release"/>.
    /// Unknown bitmaps (already disposed, or not from this cache) are ignored.
    /// </summary>
    public static void Acquire(Bitmap? bitmap)
    {
        if (bitmap is null || !EntryByBitmap.TryGetValue(bitmap, out var entry)) return;
        Interlocked.Increment(ref entry.Refs);
    }

    /// <summary>
    /// Drops a holder registered with <see cref="Acquire"/>. The last release of an
    /// evicted or invalidated bitmap disposes it (after the grace period).
    /// </summary>
    public static void Release(Bitmap? bitmap)
    {
        if (bitmap is null || !EntryByBitmap.TryGetValue(bitmap, out var entry)) return;
        var refs = Interlocked.Decrement(ref entry.Refs);
        if (refs < 0) Interlocked.Exchange(ref entry.Refs, 0);
        if (refs <= 0 && Volatile.Read(ref entry.State) == 1)
            ScheduleDispose(entry);
    }

    /// <summary>
    /// <see cref="Release"/> for a holder whose bitmap is not coming back: a song's cover on a
    /// now-playing surface once the next song replaced it (GitHub #270). When this was the last
    /// holder the entry leaves the cache too and is disposed after the grace period, instead of
    /// staying resident until the byte budget pushes it out: one such cover per song change
    /// filled the whole budget with songs already played. A bitmap another surface still holds
    /// stays cached.
    /// </summary>
    public static void ReleaseAndForget(Bitmap? bitmap)
    {
        if (bitmap is null || !EntryByBitmap.TryGetValue(bitmap, out var entry)) return;
        var refs = Interlocked.Decrement(ref entry.Refs);
        if (refs < 0) Interlocked.Exchange(ref entry.Refs, 0);
        if (refs > 0) return;
        if (Volatile.Read(ref entry.State) == 1)
        {
            ScheduleDispose(entry);
            return;
        }
        if (Cache.TryRemove(new KeyValuePair<string, CacheEntry>(entry.Key, entry)))
            OnEntryRemoved(entry);
    }

    /// <summary>
    /// Removes a cached bitmap for the given path so the next load reads fresh data from disk.
    /// The bitmap is disposed once every holder has released it.
    /// </summary>
    public static void Invalidate(string path)
    {
        // Targeted removal against the decode widths actually in use, instead of
        // enumerating Cache.Keys — that materialised a fresh List of up to MaxCacheSize
        // (2000) keys on every call, and saving metadata for a multi-track selection
        // calls this once per track.
        //
        // The width set is observed at insert time rather than hardcoded, so a new
        // DecodeWidth added in XAML can't silently escape invalidation.
        foreach (var width in _observedWidths.Keys)
        {
            // Keyed as observed: an exact width is not a bucket and must not be rounded.
            if (Cache.TryRemove($"{width}|{path}", out var removed))
                OnEntryRemoved(removed);
        }
        ArtworkThumbnailCache.Invalidate(path);
        Invalidated?.Invoke(path);
    }

    /// <summary>
    /// Settings › Clear Artwork Cache: forgets every decoded cover whose file lies under
    /// <paramref name="folder"/> (cached, or evicted but still on screen), and the colours
    /// worked out from them, then tells the controls showing one to load again. Covers
    /// written back to the same paths later are decoded fresh instead of served from memory.
    /// Returns how many cached bitmaps were dropped.
    /// </summary>
    public static int ForgetFolder(string folder)
    {
        if (string.IsNullOrEmpty(folder)) return 0;
        var dropped = 0;
        foreach (var entry in Cache.Values)
        {
            if (!IsUnder(entry.Path, folder)) continue;
            if (!Cache.TryRemove(new KeyValuePair<string, CacheEntry>(entry.Key, entry))) continue;
            dropped++;
            OnEntryRemoved(entry);
        }
        DominantColorExtractor.ForgetUnder(folder);
        ArtworkVibrantColor.ForgetUnder(folder);
        FolderInvalidated?.Invoke(folder);
        return dropped;
    }

    /// <summary>
    /// Paths a load found no file at (a cover not cached yet, or deleted by Clear Artwork Cache).
    /// A control showing the placeholder for one keeps that path; when the file is written back
    /// at the same path, <see cref="FileWritten"/> tells it to load. A hint, not a ledger: it is
    /// emptied when it grows past <see cref="MaxMissingPaths"/>.
    /// </summary>
    private static readonly ConcurrentDictionary<string, byte> MissingOnLoad = new(StringComparer.Ordinal);
    internal const int MaxMissingPaths = 4096;

    private static void NoteMissing(string path)
    {
        if (MissingOnLoad.Count >= MaxMissingPaths) MissingOnLoad.Clear();
        MissingOnLoad.TryAdd(path, 0);
    }

    /// <summary>
    /// A cover file was written (PersistenceService.ArtworkSaved, any thread). Clear Artwork Cache
    /// rebuilds the albums while the heal is already writing covers back: one written first keeps
    /// its album's path unchanged, so the control the clear reloaded (and found empty) was never
    /// told and showed the placeholder until the page was rebuilt. Only a path a load found
    /// missing is invalidated, so a first scan's thousands of new covers cost a lookup each.
    /// </summary>
    public static void FileWritten(string path)
    {
        if (!string.IsNullOrEmpty(path) && MissingOnLoad.TryRemove(path, out _))
            Invalidate(path);
    }

    /// <summary>
    /// GitHub #312: raised (any thread, once per path a session) when a cover file that is there
    /// could not be decoded. The app has the library write that album's cover again from its song
    /// (<c>ILibraryService.RepairCoverAsync</c>); a damaged file was otherwise kept for good, since
    /// every pass that heals covers skips an album whose cover file exists.
    /// </summary>
    public static event Action<string>? Undecodable;

    private static readonly ConcurrentDictionary<string, byte> ReportedUndecodable = new(StringComparer.OrdinalIgnoreCase);

    private static void NoteUndecodable(string path)
    {
        try
        {
            if (Undecodable is not { } handler || !File.Exists(path) || !ReportedUndecodable.TryAdd(path, 0)) return;
            handler(path);
        }
        catch
        {
            // A report only: the placeholder stays either way.
        }
    }

    /// <summary>Raised by <see cref="ForgetFolder"/>: controls showing a cover under the folder reload.</summary>
    public static event Action<string>? FolderInvalidated;

    /// <summary>True when <paramref name="path"/> is a file somewhere under <paramref name="folder"/>.</summary>
    public static bool IsUnder(string? path, string folder)
    {
        if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(folder)) return false;
        var root = folder.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
        return path.Length > root.Length
               && path.StartsWith(root, StringComparison.OrdinalIgnoreCase)
               && (path[root.Length] == System.IO.Path.DirectorySeparatorChar
                   || path[root.Length] == System.IO.Path.AltDirectorySeparatorChar);
    }

    /// <summary>Removes every key under <paramref name="folder"/> from a path-keyed cache.</summary>
    internal static void RemoveKeysUnder<T>(ConcurrentDictionary<string, T> cache, string folder)
    {
        foreach (var key in cache.Keys)
            if (IsUnder(key, folder)) cache.TryRemove(key, out _);
    }

    /// <summary>Normalized decode widths seen so far (used as a set; the value is unused).</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, byte> _observedWidths = new();

    /// <summary>
    /// Raised after a cached entry is removed, allowing live UI controls to reload.
    /// </summary>
    public static event Action<string>? Invalidated;

    /// <summary>
    /// Loads a bitmap from disk, caches it, and returns it.
    /// Safe to call from any thread. Returns null if the file doesn't exist or can't be decoded.
    /// </summary>
    public static Bitmap? LoadAndCache(string path)
        => LoadAndCache(path, DecodeWidth);

    public static Bitmap? LoadAndCache(string path, int decodeWidth)
        => LoadAndCache(path, decodeWidth, exact: false);

    /// <summary>
    /// As <see cref="LoadAndCache(string,int)"/>; <paramref name="exact"/> decodes and keys
    /// at <paramref name="decodeWidth"/> itself instead of its bucket.
    /// </summary>
    public static Bitmap? LoadAndCache(string path, int decodeWidth, bool exact)
        => LoadAndCache(path, decodeWidth, exact, acquire: false);

    /// <summary>
    /// As <see cref="LoadAndCache(string,int,bool)"/>; with <paramref name="acquire"/> the bitmap
    /// comes back already <see cref="Acquire"/>d for the caller, who must <see cref="Release"/> it.
    /// A decode run off the UI thread is not on screen until the UI thread gets to it, and other
    /// decodes can evict it meanwhile: only the dispose grace kept it alive, so a UI thread busier
    /// than that showed a disposed bitmap and the next layout threw. A new entry carries the hold
    /// from before it is cached, so no eviction can dispose it in between.
    /// </summary>
    internal static Bitmap? LoadAndCache(string path, int decodeWidth, bool exact, bool acquire)
    {
        try
        {
            if (DecoderOverride is null && !File.Exists(path))
            {
                NoteMissing(path);
                return null;
            }

            var width = KeyWidth(decodeWidth, exact);
            var key = BuildKey(path, width, exact);

            // Double-check: another thread may have cached this while we waited for I/O to start
            if (Cache.TryGetValue(key, out var hit))
            {
                Touch(hit);
                if (acquire) Acquire(hit.Bitmap);
                return hit.Bitmap;
            }

            // Two tiles asking for one cover at once (a rail and the grid under it, the same album
            // twice on a page) each decoded it, and the loser threw its decode away: the later
            // request waits for the decode already running and takes its result.
            var mine = new Lazy<CacheEntry?>(() => DecodeAndAdd(path, width, key, acquire), LazyThreadSafetyMode.ExecutionAndPublication);
            var flight = InFlight.GetOrAdd(key, mine);
            CacheEntry? entry;
            try
            {
                entry = flight.Value;
            }
            finally
            {
                if (ReferenceEquals(flight, mine))
                    InFlight.TryRemove(new KeyValuePair<string, Lazy<CacheEntry?>>(key, mine));
            }
            if (entry is null)
                return null;
            if (!ReferenceEquals(flight, mine))
            {
                Touch(entry);
                if (acquire) Acquire(entry.Bitmap);
                if (Volatile.Read(ref entry.State) == 2)
                {
                    if (acquire) Release(entry.Bitmap);
                    return null;   // evicted and disposed already
                }
            }
            return entry.Bitmap;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Decodes started and not finished, by cache key (see <see cref="LoadAndCache(string,int,bool,bool)"/>).</summary>
    private static readonly ConcurrentDictionary<string, Lazy<CacheEntry?>> InFlight = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// As <see cref="LoadAndCache(string,int,bool,bool)"/> with acquire (the caller releases the
    /// bitmap), run on a pool thread, but registered as running before this returns: a smaller size
    /// of the same cover asked for from now on waits for this decode and is made from it. At a song
    /// change the player asks for its cover (512 px) and then tells the play bar the path, whose
    /// 32 px cover was decoded from the file at the same moment, a second file decode per song
    /// (12-14). Bucketed widths only.
    /// </summary>
    public static Task<Bitmap?> LoadAndCacheInBackground(string path, int decodeWidth)
    {
        var width = KeyWidth(decodeWidth, exact: false);
        var key = BuildKey(path, width);
        if (Cache.TryGetValue(key, out var hit))
        {
            Touch(hit);
            Acquire(hit.Bitmap);
            return Task.FromResult<Bitmap?>(hit.Bitmap);
        }
        var mine = new Lazy<CacheEntry?>(() => DecodeAndAdd(path, width, key, acquire: true), LazyThreadSafetyMode.ExecutionAndPublication);
        if (!ReferenceEquals(InFlight.GetOrAdd(key, mine), mine))
            return Task.Run(() => LoadAndCache(path, width, exact: false, acquire: true));   // already running: join it
        return Task.Run(() =>
        {
            try
            {
                // Always through the decode, even for a file that is gone: a smaller request may
                // already have run it for this one, and the hold it took is this caller's.
                var entry = mine.Value;
                if (entry is null && DecoderOverride is null && !File.Exists(path)) NoteMissing(path);
                return entry?.Bitmap;
            }
            catch
            {
                return null;
            }
            finally
            {
                InFlight.TryRemove(new KeyValuePair<string, Lazy<CacheEntry?>>(key, mine));
            }
        });
    }

    /// <summary>
    /// Waits for a decode of <paramref name="path"/> larger than <paramref name="width"/> that is
    /// already running (or registered, <see cref="LoadAndCacheInBackground"/>), so
    /// <see cref="FromLargerDecode"/> can make this size from it. A registered decode nobody has
    /// started yet is run here, once, for both.
    /// </summary>
    private static void AwaitLargerInFlight(string path, int width)
    {
        foreach (var observed in _observedWidths.Keys)
        {
            if (observed <= width || !InFlight.TryGetValue($"{observed}|{path}", out var larger)) continue;
            try { _ = larger.Value; }
            catch { /* that decode failed: this one reads the file itself */ }
            return;
        }
    }

    /// <summary>The decode behind a cache miss: <paramref name="width"/> pixels of <paramref name="path"/>,
    /// cached under <paramref name="key"/> (held for the caller with <paramref name="acquire"/>).</summary>
    private static CacheEntry? DecodeAndAdd(string path, int width, string key, bool acquire)
    {
        AwaitLargerInFlight(path, width);
        // A size of a cover already decoded larger (an Albums tile, then Search's smaller tile
        // or a song row) is made from that decode: the file is not read and decoded again.
        var bitmap = FromLargerDecode(path, width);
        if (bitmap is null && DecoderOverride is { } decoder)
            bitmap = decoder(path, width);
        else if (bitmap is null)
        {
            // Not Bitmap.DecodeToWidth(Stream): that path rents a file-sized buffer
            // from ArrayPool<byte>.Shared per decode, and the pool kept 224 MB of
            // them after one screen of covers. Skia reads the file itself here, or
            // the downscaled copy the thumbnail cache kept from an earlier decode.
            using var decoded = ArtworkThumbnailCache.DecodeToWidth(path, width);
            bitmap = decoded is null ? null : Helpers.SkiaArtworkDecoder.ToAvaloniaBitmap(decoded);
            if (bitmap is null) NoteUndecodable(path);
        }
        if (bitmap is null)
            return null;

        var counter = Interlocked.Increment(ref _accessCounter);
        var newEntry = new CacheEntry(key, path, width, bitmap, counter);
        if (acquire) newEntry.Refs = 1;

        if (!Cache.TryAdd(key, newEntry))
        {
            // Another thread won the race — discard our decode
            bitmap.Dispose();
            if (Cache.TryGetValue(key, out var existing))
            {
                Touch(existing);
                if (acquire) Acquire(existing.Bitmap);
                return existing;
            }
            return null;
        }
        EntryByBitmap[bitmap] = newEntry;
        Interlocked.Add(ref _totalBytes, newEntry.Bytes);
        // The decoded pixels live in native (Skia) memory the GC can't see. They are
        // freed by TryDispose (evicted and unheld), never by a finalizer, so telling
        // the GC about them only bought induced gen2 collections (see UseMemoryPressure).
        if (UseMemoryPressure)
        {
            GC.AddMemoryPressure(newEntry.Bytes);
            Interlocked.Add(ref _pressureBytes, newEntry.Bytes);
            newEntry.Pressured = true;
        }

        // Evict if over capacity — non-blocking; skip if another thread is already evicting
        if ((Cache.Count > MaxCacheSize || Interlocked.Read(ref _totalBytes) > MaxCacheBytes) &&
            Interlocked.CompareExchange(ref _evictLock, 1, 0) == 0)
        {
            try { EvictOldest(); }
            finally { Interlocked.Exchange(ref _evictLock, 0); }
        }

        return newEntry;
    }

    /// <summary>
    /// <paramref name="width"/> pixels of <paramref name="path"/> resampled from the smallest
    /// cached decode at least that wide, or null when there is none (or it went meanwhile). Close
    /// sizes (half to full width: a 180 dp tile's decode for a 140 dp one) take a Catmull-Rom cubic,
    /// which needs no more than its 4×4 taps there and keeps the edges a file decode at that size
    /// has (105% of its edge contrast on a detailed cover, where drawing the larger decode shrunk
    /// keeps 90%: MobileCoverDecodeTests); stronger shrinks take the decoder's own trilinear
    /// (mipmapped) downscale. Either way the result is drawn 1:1 like a decode of its own, so a
    /// PixelExact surface stays sharp.
    /// </summary>
    private static Bitmap? FromLargerDecode(string path, int width)
    {
        CacheEntry? larger = null;
        foreach (var observed in _observedWidths.Keys)
        {
            if (observed <= width || !Cache.TryGetValue($"{observed}|{path}", out var entry)) continue;
            if (larger is null || observed < larger.Width) larger = entry;
        }
        if (larger is null) return null;
        var source = larger.Bitmap;
        Acquire(source);
        try
        {
            if (!EntryByBitmap.ContainsKey(source) || Volatile.Read(ref larger.State) == 2) return null;
            var size = source.PixelSize;
            if (size.Width < width || size.Height <= 0) return null;
            using var pixels = new SkiaSharp.SKBitmap(new SkiaSharp.SKImageInfo(size.Width, size.Height,
                SkiaSharp.SKColorType.Bgra8888, SkiaSharp.SKAlphaType.Premul));
            source.CopyPixels(new Avalonia.PixelRect(size), pixels.GetPixels(), pixels.ByteCount, pixels.RowBytes);
            using var resized = Resized(pixels, width);
            var made = new WriteableBitmap(new Avalonia.PixelSize(resized.Width, resized.Height), new Avalonia.Vector(96, 96),
                Avalonia.Platform.PixelFormat.Bgra8888, Avalonia.Platform.AlphaFormat.Premul);
            using (var target = made.Lock())
                resized.PeekPixels().ReadPixels(resized.Info, target.Address, target.RowBytes);
            return made;
        }
        catch
        {
            return null;   // the file decode below still runs
        }
        finally
        {
            Release(source);
        }
    }

    /// <summary><paramref name="from"/> shrunk to <paramref name="width"/> (see <see cref="FromLargerDecode"/>).
    /// The caller owns the result. Internal for tests.</summary>
    internal static SkiaSharp.SKBitmap Resized(SkiaSharp.SKBitmap from, int width)
    {
        var info = new SkiaSharp.SKImageInfo(width, Math.Max(1, (int)Math.Round(from.Height * (width / (double)from.Width))),
            SkiaSharp.SKColorType.Bgra8888, SkiaSharp.SKAlphaType.Premul);
        if (width * 2 < from.Width) return Helpers.SkiaArtworkDecoder.Downscale(from, info);
        var result = new SkiaSharp.SKBitmap(info);
        using var canvas = new SkiaSharp.SKCanvas(result);
        using var image = SkiaSharp.SKImage.FromBitmap(from);
        canvas.DrawImage(image, new SkiaSharp.SKRect(0, 0, info.Width, info.Height),
            new SkiaSharp.SKSamplingOptions(SkiaSharp.SKCubicResampler.CatmullRom));
        return result;
    }

    private static void EvictOldest()
    {
        // Evict oldest-accessed entries until both budgets sit at three quarters. The
        // hysteresis keeps the next few decodes from re-triggering a sort of the whole
        // cache. The old rule ("drop at least a batch of 200") never stopped early on
        // a cache that held fewer than 200 entries, so at the byte budget every
        // overflow flushed the entire cache, on-screen covers included, and the grid
        // re-decoded what it was already showing.
        var byteTarget = MaxCacheBytes / 4 * 3;
        var countTarget = MaxCacheSize / 4 * 3;
        var ordered = Cache.Values.OrderBy(e => Interlocked.Read(ref e.LastAccess)).ToList();
        foreach (var entry in ordered)
        {
            if (Cache.Count <= countTarget && Interlocked.Read(ref _totalBytes) <= byteTarget)
                break;

            if (Cache.TryRemove(entry.Key, out var removed))
                OnEntryRemoved(removed);
        }
    }

    /// <summary>
    /// Drops every cached bitmap no control holds (<see cref="Acquire"/>), for when the window
    /// has gone to the background: the cache otherwise stays at its byte budget of covers from
    /// pages that are not shown, in native memory, for as long as the app sits in the tray.
    /// Covers on screen stay. A dropped cover is decoded again when a page shows it (from the
    /// thumbnail disk cache for grid sizes). Returns how many entries and approximate bytes went.
    /// </summary>
    public static (int Count, long Bytes) TrimUnheld()
    {
        int count = 0;
        long bytes = 0;
        foreach (var entry in Cache.Values)
        {
            if (Volatile.Read(ref entry.Refs) > 0) continue;
            if (!Cache.TryRemove(new KeyValuePair<string, CacheEntry>(entry.Key, entry))) continue;
            count++;
            bytes += entry.Bytes;
            OnEntryRemoved(entry);
        }
        return (count, bytes);
    }

    private static void OnEntryRemoved(CacheEntry removed)
    {
        Interlocked.Add(ref _totalBytes, -removed.Bytes);
        Volatile.Write(ref removed.State, 1);
        // Held on screen: the last Release disposes it. Otherwise dispose after the
        // grace period, which covers a TryGet that handed the bitmap out a moment ago
        // and is about to Acquire it on the UI thread.
        ScheduleDispose(removed);
    }

    private static void ScheduleDispose(CacheEntry entry)
    {
        var grace = DisposeGrace;
        if (grace <= TimeSpan.Zero)
        {
            TryDispose(entry);
            return;
        }
        _ = Task.Delay(grace).ContinueWith(_ => TryDispose(entry), TaskScheduler.Default);
    }

    /// <summary>Disposes the entry's bitmap when it has left the cache and nobody holds it.</summary>
    private static void TryDispose(CacheEntry entry)
    {
        if (Volatile.Read(ref entry.Refs) > 0) return; // Release will reschedule
        if (Interlocked.CompareExchange(ref entry.State, 2, 1) != 1) return; // still cached, or already disposed
        EntryByBitmap.TryRemove(entry.Bitmap, out _);
        try { Disposing?.Invoke(entry.Bitmap); }
        catch { /* a listener's failure must not keep the bitmap alive */ }
        try { entry.Bitmap.Dispose(); }
        catch { /* a bitmap the platform already tore down */ }
        if (!entry.Pressured) return;
        Interlocked.Add(ref _pressureBytes, -entry.Bytes);
        try { GC.RemoveMemoryPressure(entry.Bytes); }
        catch { /* mismatched pressure is non-fatal */ }
    }

    /// <summary>
    /// Raised (on any thread) right before a cached bitmap is disposed: what was made from it
    /// (the lyrics page's blurred copy, PreBlurredArtworkConverter) can be freed with it instead
    /// of waiting for the finalizer.
    /// </summary>
    public static event Action<Bitmap>? Disposing;

    /// <summary>Test seam: raised by <see cref="ClearForTests"/> before it disposes the bitmaps.</summary>
    internal static event Action? ClearingForTests;

    /// <summary>
    /// Test seam: drops every entry and disposes every live bitmap, held or not, so
    /// one test's leftovers (a closed window still holding a cover) cannot leak into
    /// the next test's counts.
    /// </summary>
    internal static void ClearForTests()
    {
        // First: a control still on screen (a window a test left open) must let go of its
        // cover, or its next layout reads a disposed bitmap and throws.
        // A load the previous test started must land before the next test's decoder is set, and
        // before the controls let go below (a load landing after would put a bitmap back up).
        Noctis.Controls.CachedImage.WaitForLoadsForTests(TimeSpan.FromSeconds(30));
        ClearingForTests?.Invoke();
        MissingOnLoad.Clear();
        ReportedUndecodable.Clear();
        foreach (var key in Cache.Keys.ToList())
        {
            if (Cache.TryRemove(key, out var removed))
            {
                Interlocked.Add(ref _totalBytes, -removed.Bytes);
                Volatile.Write(ref removed.State, 1);
            }
        }
        foreach (var entry in EntryByBitmap.Values.ToList())
        {
            Interlocked.Exchange(ref entry.Refs, 0);
            Volatile.Write(ref entry.State, 1);
            TryDispose(entry);
        }
        Interlocked.Exchange(ref _totalBytes, 0);
    }

    private static string BuildKey(string path, int decodeWidth, bool exact = false)
    {
        var width = KeyWidth(decodeWidth, exact);
        _observedWidths.TryAdd(width, 0);
        return $"{width}|{path}";
    }

    /// <summary>The width a request is decoded and keyed at: its bucket, or itself when exact.</summary>
    private static int KeyWidth(int decodeWidth, bool exact)
        => exact ? Math.Clamp(decodeWidth, 1, MaxExactWidth) : NormalizeDecodeWidth(decodeWidth);

    /// <summary>
    /// Rounds a requested decode width up to its bucket (64–2048). Grids and lists ask
    /// for ≤ 1024; the artist hero (a portrait stretched across the window) asks for
    /// 2048 so an 1800px photo is decoded at its own resolution instead of being halved
    /// and re-enlarged. Public so controls can size their request the same way.
    /// </summary>
    public static int NormalizeDecodeWidth(int decodeWidth)
    {
        if (decodeWidth <= 0) return DecodeWidth;
        var clamped = Math.Clamp(decodeWidth, 64, 2048);
        foreach (var b in Buckets)
            if (clamped <= b) return b;
        return 2048;
    }
}

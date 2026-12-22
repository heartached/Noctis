using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Noctis.Helpers;
using Noctis.Localization;
using Noctis.Models;

namespace Noctis.ViewModels;

/// <summary>
/// Edit Info on a whole album › File (owner 12-14): what the album's files are, from what the
/// library already holds for each song (no tag is read): a summary (songs, total length and
/// size, formats, lossless or not, the shared sample rate, the folder) and one row per song in
/// album order. The rows are built the first time the page shows, the existence checks off the
/// UI thread, and dropped when the window closes.
/// </summary>
public partial class MetadataViewModel
{
    /// <summary>The album File page's position in MetadataWindow's TabControl (after the song
    /// File page, which album mode hides).</summary>
    public const int AlbumFileTabIndex = 9;

    /// <summary>The album File page shows for a whole album, not a multi-song selection.</summary>
    public bool ShowAlbumFileTab => _albumScoped && !_multiSelect && _albumTracks is { Count: > 1 };

    /// <summary>Owner 12-14: an album of one song (a single) shows that song's own File page, the
    /// one the song's Metadata shows, in place of a summary and a list of one row.</summary>
    internal bool IsOneSongAlbum => _albumScoped && !_multiSelect && _albumTracks is { Count: 1 };

    /// <summary>Disc headers and song rows of the page's list; null until the page first shows
    /// and again once the window closed.</summary>
    [ObservableProperty] private IReadOnlyList<object>? _albumFileItems;

    [ObservableProperty] private bool _isAlbumFileLoaded;
    [ObservableProperty] private string _albumFileSongCount = string.Empty;
    [ObservableProperty] private string _albumFileDuration = string.Empty;
    [ObservableProperty] private string _albumFileSize = string.Empty;
    [ObservableProperty] private string _albumFileFormats = string.Empty;
    [ObservableProperty] private string _albumFileQuality = string.Empty;
    [ObservableProperty] private string _albumFileSampleInfo = string.Empty;
    [ObservableProperty] private string _albumFileFolder = string.Empty;

    /// <summary>The folder Show in folder and Copy path use: the first song's that is on this
    /// computer; empty when none is.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ShowAlbumInFolderCommand))]
    [NotifyCanExecuteChangedFor(nameof(CopyAlbumPathCommand))]
    private string _albumFolderPath = string.Empty;

    /// <summary>The song Show in folder selects (the first one found on disk).</summary>
    private string _albumShowInFolderFile = string.Empty;

    [ObservableProperty] private bool _isAlbumPathCopied;
    private CancellationTokenSource? _albumPathCopiedCts;

    private Task? _albumFileLoad;
    private CancellationTokenSource? _albumFileCts;

    /// <summary>The running or finished build of the page (tests wait on it); null before the
    /// page first showed.</summary>
    internal Task? AlbumFileLoad => _albumFileLoad;

    /// <summary>Checks whether a song's file is on disk. Runs off the UI thread; tests replace it.</summary>
    internal Func<string, bool> AlbumFileExists { get; set; } = File.Exists;

    /// <summary>The header's quality badge for several songs; null for one song.</summary>
    internal sealed record HeaderQuality(string Badge, string Detail, string Description, string HoverTitle);

    private HeaderQuality? _albumHeaderQuality;

    private HeaderQuality? AlbumHeaderQuality =>
        _albumScoped && _albumTracks is { Count: > 0 } tracks
            ? _albumHeaderQuality ??= ComputeHeaderQuality(tracks)
            : null;

    private EventHandler? _headerQualityCultureHandler;

    /// <summary>A language switch while the editor is open: the badge (cached for an album) and
    /// its hover lines in the new language.</summary>
    private void OnHeaderQualityCultureChanged(object? sender, EventArgs e)
    {
        _albumHeaderQuality = null;
        OnPropertyChanged(nameof(HeaderAudioQualityBadge));
        OnPropertyChanged(nameof(HeaderAudioQualityDetail));
        OnPropertyChanged(nameof(HeaderAudioQualityDescription));
        OnPropertyChanged(nameof(HeaderAudioQualityHoverTitle));
    }

    /// <summary>
    /// The header badge for several songs, by the File page's lossless rule: every song Hi-Res
    /// Lossless → "Hi-Res Lossless", every song lossless → "Lossless", lossless and lossy songs →
    /// "Mixed" (the album page's word), none lossless → the codec as for one lossy song ("MP3"),
    /// or nothing when they differ. The hover's line is the songs' own when they all share it.
    /// </summary>
    internal static HeaderQuality ComputeHeaderQuality(IReadOnlyList<Track> tracks)
    {
        var lossless = tracks.Where(t => t.IsLossless).ToList();
        var lossy = tracks.Where(t => !t.IsLossless && t.CodecShortName.Length > 0).ToList();
        static string Common(IEnumerable<Track> songs)
        {
            var lines = songs.Select(t => t.AudioQualityDetailedInfo).Distinct().Take(2).ToList();
            return lines.Count == 1 ? lines[0] : string.Empty;
        }
        if (lossless.Count > 0 && lossy.Count > 0)
        {
            var mixed = Loc.T("Statistics.MixedQuality");
            var codecs = string.Join(", ", lossy.Select(t => t.CodecShortName).Distinct());
            return new HeaderQuality(mixed, Loc.T("Statistics.MixedQualityDetail", lossless.Count, lossy.Count, codecs),
                Loc.T("Statistics.MixedMeaning"), mixed);
        }
        if (lossless.Count > 0)
        {
            var badge = lossless.All(t => t.IsHiResLossless) ? Loc.T("Statistics.HiResLossless") : Loc.T("Statistics.Lossless");
            return new HeaderQuality(badge, Common(lossless), Loc.T("Statistics.LosslessMeaning"), string.Empty);
        }
        var names = lossy.Select(t => t.CodecShortName).Distinct().ToList();
        return names.Count == 1
            ? new HeaderQuality(names[0], Common(lossy), Loc.T("Statistics.LossyMeaning"), names[0])
            : new HeaderQuality(string.Empty, string.Empty, string.Empty, string.Empty);
    }

    /// <summary>Builds the page once, the first time it shows.</summary>
    private void EnsureAlbumFileRows()
    {
        if (_albumFileLoad != null || !ShowAlbumFileTab) return;
        var cts = _albumFileCts = new CancellationTokenSource();
        _albumFileLoad = LoadAlbumFileAsync(cts.Token);
    }

    private async Task LoadAlbumFileAsync(CancellationToken ct)
    {
        var tracks = InAlbumFileOrder(_albumTracks!);
        var exists = AlbumFileExists;
        bool[] onDisk;
        try
        {
            // The only disk work: one existence check per song, off the UI thread.
            onDisk = await Task.Run(() =>
            {
                var result = new bool[tracks.Count];
                for (var i = 0; i < tracks.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var t = tracks[i];
                    if (!IsLocalFile(t)) continue;
                    try { result[i] = exists(t.FilePath); }
                    catch { result[i] = false; }
                }
                return result;
            }, ct);
        }
        catch (OperationCanceledException) { return; }
        if (ct.IsCancellationRequested) return;
        ApplyAlbumFile(tracks, onDisk);
    }

    /// <summary>The album page's order: disc, then track number (none last), then title.</summary>
    internal static List<Track> InAlbumFileOrder(IEnumerable<Track> tracks) =>
        tracks
            .OrderBy(t => t.DiscNumber <= 0 ? 1 : t.DiscNumber)
            .ThenBy(t => t.TrackNumber <= 0 ? int.MaxValue : t.TrackNumber)
            .ThenBy(t => t.Title, StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>A song with a file on this computer (not streamed, not a URI).</summary>
    private static bool IsLocalFile(Track t) =>
        !t.IsRemoteStream && t.HasFilesystemPath && !string.IsNullOrEmpty(t.FilePath);

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private void ApplyAlbumFile(List<Track> tracks, bool[] onDisk)
    {
        // ── Summary ──
        AlbumFileSongCount = tracks.Count.ToString(Loc.Instance.Culture);

        var total = TimeSpan.Zero;
        long size = 0;
        int lossless = 0, lossy = 0;
        foreach (var t in tracks)
        {
            if (t.Duration > TimeSpan.Zero) total += t.Duration;
            if (t.FileSize > 0) size += t.FileSize;
            if (t.IsLossless) lossless++; else lossy++;
        }
        AlbumFileDuration = total.TotalHours >= 1
            ? Loc.T("Duration.HoursMinutes", (int)total.TotalHours, total.Minutes)
            : Loc.T("Duration.MinutesSeconds", total.Minutes, total.Seconds);
        AlbumFileSize = size > 0 ? new AudioFileInfo { FileSize = size }.FileSizeFormatted : string.Empty;
        AlbumFileFormats = string.Join(", ", tracks
            .Select(t => AudioFileInfo.NameCodec(t.Codec, t.FilePath))
            .Where(n => n.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase));
        AlbumFileQuality = lossy == 0 ? Loc.T("Statistics.Lossless")
            : lossless == 0 ? Loc.T("Settings.Lossy")
            : Loc.T("Metadata.AlbumMixedQuality", lossless, lossy);

        var first = tracks[0];
        AlbumFileSampleInfo = tracks.All(t => t.SampleRate == first.SampleRate && t.BitsPerSample == first.BitsPerSample)
            ? SampleInfo(first)
            : Loc.T("Metadata.Mixed");

        var folders = new List<string>();
        foreach (var t in tracks)
        {
            if (!IsLocalFile(t)) continue;
            var dir = Path.GetDirectoryName(t.FilePath);
            if (string.IsNullOrEmpty(dir)) continue;
            if (!folders.Any(f => string.Equals(f, dir, PathComparison))) folders.Add(dir);
        }
        if (folders.Count == 1) AlbumFileFolder = folders[0];
        else if (folders.Count > 1)
        {
            var parent = CommonParent(folders);
            AlbumFileFolder = parent.Length > 0
                ? Loc.T("Metadata.AlbumFolders", folders.Count, parent)
                : Loc.T("Metadata.AlbumFoldersNoParent", folders.Count);
        }
        else AlbumFileFolder = string.Empty;

        // Show in folder / Copy path: the first song on disk (several folders: its folder).
        var firstOnDisk = tracks.Where((t, i) => onDisk[i]).FirstOrDefault();
        _albumShowInFolderFile = firstOnDisk?.FilePath ?? string.Empty;
        AlbumFolderPath = firstOnDisk != null
            ? Path.GetDirectoryName(firstOnDisk.FilePath) ?? string.Empty
            : string.Empty;

        // ── Rows ──
        var discs = tracks.Select(t => t.DiscNumber <= 0 ? 1 : t.DiscNumber).Distinct().Count();
        var items = new List<object>(tracks.Count + (discs > 1 ? discs : 0));
        var lastDisc = int.MinValue;
        for (var i = 0; i < tracks.Count; i++)
        {
            var t = tracks[i];
            var disc = t.DiscNumber <= 0 ? 1 : t.DiscNumber;
            if (discs > 1 && disc != lastDisc)
                items.Add(new AlbumFileDiscHeader(Loc.T("AlbumDetail.Disc", disc)));
            lastDisc = disc;
            items.Add(BuildRow(t, onDisk[i]));
        }
        AlbumFileItems = items;
        IsAlbumFileLoaded = true;
    }

    private static AlbumFileRow BuildRow(Track t, bool onDisk)
    {
        var local = IsLocalFile(t);
        var isLossless = t.IsLossless;
        var fileName = Path.GetFileName(t.FilePath) ?? string.Empty;
        var folder = local ? Path.GetDirectoryName(t.FilePath) ?? string.Empty : string.Empty;
        var tip = new List<string> { t.Title };
        if (local)
        {
            if (fileName.Length > 0) tip.Add(fileName);
            if (folder.Length > 0) tip.Add(folder);
            if (!onDisk) tip.Add(Loc.T("Metadata.FileMissing"));
        }
        else tip.Add(Loc.T("Metadata.NoLocalFile"));
        return new AlbumFileRow
        {
            Number = t.TrackNumber > 0 ? t.TrackNumber.ToString(Loc.Instance.Culture) : string.Empty,
            Title = t.Title,
            Format = AudioFileInfo.NameCodec(t.Codec, t.FilePath),
            SampleInfo = SampleInfo(t),
            Bitrate = t.Bitrate > 0 ? $"{t.Bitrate} kbps" : string.Empty,
            Duration = t.Duration > TimeSpan.Zero
                ? new AudioFileInfo { Duration = t.Duration }.DurationFormatted
                : string.Empty,
            Size = t.FileSize > 0 ? new AudioFileInfo { FileSize = t.FileSize }.FileSizeFormatted : string.Empty,
            DetailLine = string.Join(" · ", new[]
            {
                AudioFileInfo.NameCodec(t.Codec, t.FilePath), SampleInfo(t),
                t.Bitrate > 0 ? $"{t.Bitrate} kbps" : string.Empty,
                t.FileSize > 0 ? new AudioFileInfo { FileSize = t.FileSize }.FileSizeFormatted : string.Empty,
            }.Where(p => p.Length > 0)),
            IsLossless = isLossless,
            QualityText = isLossless ? Loc.T("Statistics.Lossless") : Loc.T("Settings.Lossy"),
            FilePath = t.FilePath,
            FileName = fileName,
            Folder = folder,
            Tooltip = string.Join("\n", tip),
            CanShowInFolder = onDisk,
            CanCopyPath = local,
            IsMissing = local && !onDisk,
        };
    }

    /// <summary>"48 kHz · 24 bit", "320 kbps" files: "44.1 kHz"; empty when the library has no rate.</summary>
    internal static string SampleInfo(Track t)
    {
        var info = new AudioFileInfo { FilePath = t.FilePath, Codec = t.Codec ?? string.Empty, SampleRate = t.SampleRate, BitsPerSample = t.BitsPerSample };
        var rate = t.SampleRate > 0 ? info.SampleRateFormatted : string.Empty;
        var bits = t.BitsPerSample > 0 && !Track.IsDsdFile(t.FilePath, t.Codec) ? $"{t.BitsPerSample} bit" : string.Empty;
        if (rate.Length > 0 && bits.Length > 0) return $"{rate} · {bits}";
        return rate.Length > 0 ? rate : bits;
    }

    /// <summary>The deepest folder holding all <paramref name="folders"/>; empty when they share
    /// none (different drives).</summary>
    internal static string CommonParent(IReadOnlyList<string> folders)
    {
        static string[] Parts(string p) => p.Split(new[] { '/', '\\' }, StringSplitOptions.None);
        var first = Parts(folders[0]);
        var common = first.Length;
        foreach (var f in folders.Skip(1))
        {
            var parts = Parts(f);
            var n = Math.Min(common, parts.Length);
            var i = 0;
            while (i < n && string.Equals(parts[i], first[i], PathComparison)) i++;
            common = i;
        }
        if (common == 0) return string.Empty;
        // Rebuild from the first folder's own text so its separators are kept.
        var length = 0;
        for (var i = 0; i < common; i++) length += first[i].Length + (i > 0 ? 1 : 0);
        var parent = folders[0][..length];
        // "C:" alone or "" (a root "/") reads better as the root itself.
        if (parent.Length == 0) return folders[0][..1];
        if (parent.EndsWith(':')) return parent + folders[0][length];
        return parent;
    }

    private bool CanShowAlbumInFolder() => _albumShowInFolderFile.Length > 0;

    [RelayCommand(CanExecute = nameof(CanShowAlbumInFolder))]
    private void ShowAlbumInFolder() => PlatformHelper.ShowInFileManager(_albumShowInFolderFile);

    private bool CanCopyAlbumPath(Avalonia.Controls.Window? window) => AlbumFolderPath.Length > 0;

    [RelayCommand(AllowConcurrentExecutions = true, CanExecute = nameof(CanCopyAlbumPath))]
    private async Task CopyAlbumPath(Avalonia.Controls.Window? window)
    {
        if (AlbumFolderPath.Length == 0 || !await SetPathClipboardText(window, AlbumFolderPath)) return;
        _albumPathCopiedCts?.Cancel();
        var cts = _albumPathCopiedCts = new CancellationTokenSource();
        IsAlbumPathCopied = true;
        try { await PathCopiedHold(cts.Token); }
        catch (OperationCanceledException) { return; }
        finally { cts.Dispose(); }
        if (!ReferenceEquals(_albumPathCopiedCts, cts)) return;
        _albumPathCopiedCts = null;
        IsAlbumPathCopied = false;
    }

    [RelayCommand]
    private void ShowAlbumSongInFolder(AlbumFileRow? row)
    {
        if (row is { CanShowInFolder: true }) PlatformHelper.ShowInFileManager(row.FilePath);
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task CopyAlbumSongPath(AlbumFileRow? row)
    {
        if (row is not { CanCopyPath: true }) return;
        if (!await SetPathClipboardText(_albumFileWindow?.Invoke(), row.FilePath)) return;
        row.CopiedCts?.Cancel();
        var cts = row.CopiedCts = new CancellationTokenSource();
        row.IsCopied = true;
        try { await PathCopiedHold(cts.Token); }
        catch (OperationCanceledException) { return; }
        finally { cts.Dispose(); }
        if (!ReferenceEquals(row.CopiedCts, cts)) return;
        row.CopiedCts = null;
        row.IsCopied = false;
    }

    /// <summary>The window whose clipboard a row's Copy path uses (the view sets it; a row
    /// button's parameter is the row itself).</summary>
    private Func<Avalonia.Controls.Window?>? _albumFileWindow;

    /// <summary>The view tells which window's clipboard row copies use.</summary>
    public void SetAlbumFileWindow(Func<Avalonia.Controls.Window?>? window) => _albumFileWindow = window;

    /// <summary>The window closed: stop the build and the "Copied!" holds, drop the rows, and let
    /// go of the language event.</summary>
    public void ReleaseAlbumFile()
    {
        Localization.Loc.Instance.CultureChanged -= _headerQualityCultureHandler;
        _albumFileCts?.Cancel();
        _albumFileCts = null;
        var cts = _albumPathCopiedCts;
        _albumPathCopiedCts = null;
        cts?.Cancel();
        IsAlbumPathCopied = false;
        if (AlbumFileItems is { } items)
            foreach (var row in items.OfType<AlbumFileRow>())
            {
                row.CopiedCts?.Cancel();
                row.CopiedCts = null;
            }
        AlbumFileItems = null;
        _albumFileWindow = null;
    }
}

/// <summary>A disc's title over its songs in the album File list ("Disc 2").</summary>
public sealed record AlbumFileDiscHeader(string Text);

/// <summary>One song of the album File list: what the library holds of its file.</summary>
public sealed partial class AlbumFileRow : ObservableObject
{
    public string Number { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string Format { get; init; } = string.Empty;
    public string SampleInfo { get; init; } = string.Empty;
    public string Bitrate { get; init; } = string.Empty;
    public string Duration { get; init; } = string.Empty;
    public string Size { get; init; } = string.Empty;
    /// <summary>The row's second line: "FLAC · 96 kHz · 24 bit · 1411 kbps · 50.0 MB".</summary>
    public string DetailLine { get; init; } = string.Empty;
    public bool IsLossless { get; init; }
    public string QualityText { get; init; } = string.Empty;
    public string FilePath { get; init; } = string.Empty;
    public string FileName { get; init; } = string.Empty;
    public string Folder { get; init; } = string.Empty;
    /// <summary>Title, file name and folder (or why there is no file), one per line.</summary>
    public string Tooltip { get; init; } = string.Empty;
    /// <summary>The file is on this computer: Show in folder can select it.</summary>
    public bool CanShowInFolder { get; init; }
    /// <summary>The song has a path on this computer (found or not): Copy path copies it.</summary>
    public bool CanCopyPath { get; init; }
    /// <summary>The library has a path here but the file is not there.</summary>
    public bool IsMissing { get; init; }

    /// <summary>Copy path just copied this row's path (its icon shows the check).</summary>
    [ObservableProperty] private bool _isCopied;
    internal CancellationTokenSource? CopiedCts { get; set; }
}

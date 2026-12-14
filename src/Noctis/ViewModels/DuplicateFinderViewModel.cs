using System.Collections.ObjectModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Noctis.Helpers;
using Noctis.Models;
using Noctis.Services;

namespace Noctis.ViewModels;

/// <summary>
/// Drives the duplicate-finder dialog: scan into groups, let the user choose which copies
/// to delete (best copy pre-kept), and delete the selected files after explicit confirmation
/// via the Delete button. Nothing is deleted until the user clicks Delete.
/// </summary>
public partial class DuplicateFinderViewModel : ViewModelBase
{
    private readonly IDuplicateFinderService _service;

    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _statusMessage = string.Empty;

    /// <summary>What a delete did ("Deleting…", "Deleted 768 files"): the one line under the
    /// list (owner 12-12: no group count, the list shows the groups).</summary>
    [ObservableProperty] private string _resultMessage = string.Empty;
    [ObservableProperty] private int _selectedCount;
    [ObservableProperty] private bool _hasSelection;
    /// <summary>False while scanning and when nothing was found: the list area then shows <see cref="ListMessage"/>.</summary>
    [ObservableProperty] private bool _hasGroups;
    /// <summary>What the empty list area says: scanning, or no duplicates.</summary>
    [ObservableProperty] private string _listMessage = string.Empty;

    public ObservableCollection<DupGroup> Groups { get; } = new();

    /// <summary>Discord (Halil, 12-13): the second mode, Link &amp; Save Space. The same song on
    /// different releases keeps one file and every release lists it (<see cref="ReleaseLinkMatcher"/>).
    /// False is the Duplicates mode, which the dialog opens in.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDuplicatesMode))]
    private bool _isLinkMode;

    /// <summary>The other side of the mode switch (<see cref="IsLinkMode"/>).</summary>
    public bool IsDuplicatesMode
    {
        get => !IsLinkMode;
        set => IsLinkMode = !value;
    }

    /// <summary>Link &amp; Save Space's list: one entry per pair of releases, each with its songs.</summary>
    public ObservableCollection<LinkPair> LinkPairs { get; } = new();

    /// <summary>Link &amp; Save Space: the ticked songs and the space they free ("14 songs · frees 446 MB").</summary>
    [ObservableProperty] private string _linkSummary = string.Empty;

    private IReadOnlyList<object> _duplicateEntries = Array.Empty<object>();
    private IReadOnlyList<object> _linkEntries = Array.Empty<object>();
    private IReadOnlyDictionary<Guid, ReleaseFacts> _releases = new Dictionary<Guid, ReleaseFacts>();
    private bool _duplicatesScanned;
    private bool _linksScanned;

    /// <summary>What the list shows: each group's header followed by its copy rows, flat.
    /// One virtualized list of equal-height rows instead of one item per group: groups are
    /// 2-4 copies tall, so the panel's size estimate (the average of the few realized groups)
    /// swung the extent while dragging the scrollbar and the thumb jumped. Set once per scan
    /// (one Reset, not an Add per row).</summary>
    [ObservableProperty] private IReadOnlyList<object> _entries = Array.Empty<object>();

    public event EventHandler? Closed;

    /// <summary>Asks before deleting. The dialog points it at itself: the default prompt is
    /// owned by the main window, which this modal tool window covers, so the question opened
    /// behind it (#235) and the only way to reach it was to close the tool.</summary>
    public Func<string, Task<bool>> Confirm { get; set; } = Views.ConfirmationDialog.ShowAsync;

    /// <summary>Points the live playlists at the kept copies of deleted duplicates (tests swap
    /// it). Only copies that really left the library: a file the trash refused stays, and so
    /// do its playlist places.</summary>
    internal Func<IReadOnlyDictionary<Guid, Guid>, Task> RepointPlaylists { get; set; } = static keptCopyOf =>
    {
        var library = App.Services?.GetService<ILibraryService>();
        if (library == null || keptCopyOf.Count == 0) return Task.CompletedTask;
        var present = new HashSet<Guid>(library.AllTracks.Select(t => t.Id));
        var remap = keptCopyOf.Where(kv => !present.Contains(kv.Key) && present.Contains(kv.Value))
            .ToDictionary(kv => kv.Key, kv => kv.Value);
        if (remap.Count == 0) return Task.CompletedTask;
        return App.Services?.GetService<MainWindowViewModel>()?.Sidebar.ApplyTrackIdRemapAsync(remap)
               ?? Task.CompletedTask;
    };

    public DuplicateFinderViewModel(IDuplicateFinderService service)
    {
        _service = service;
        _ = ScanAsync();
    }

    private static string L(string key) => Localization.Loc.T(key);
    private static string L(string key, params object[] args) => Localization.Loc.T(key, args);

    /// <summary>"1 file" / "12 files".</summary>
    private static string Files(int n) => n == 1 ? L("DuplicateFinder.FilesOne") : L("DuplicateFinder.FilesMany", n);

    [RelayCommand]
    private Task Rescan() => ScanAsync();

    private static string Songs(int n) => n == 1 ? L("DuplicateFinder.SongsOne") : L("DuplicateFinder.SongsMany", n);

    partial void OnIsLinkModeChanged(bool value)
    {
        ResultMessage = string.Empty;
        ShowMode();
        // Each mode scans the first time it is shown; a switch during a scan is caught up by
        // ScanAsync when that scan ends.
        if (!(value ? _linksScanned : _duplicatesScanned)) _ = ScanAsync();
    }

    /// <summary>Scans the mode on show; when the mode was switched meanwhile, then that one too.</summary>
    private async Task ScanAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            ResultMessage = string.Empty;
            while (true)
            {
                var link = IsLinkMode;
                if (link) { _linksScanned = false; LinkPairs.Clear(); _linkEntries = Array.Empty<object>(); }
                else { _duplicatesScanned = false; Groups.Clear(); _duplicateEntries = Array.Empty<object>(); }
                ShowMode();

                if (link) await ScanLinksAsync();
                else await ScanDuplicatesAsync();
                ShowMode();
                if (IsLinkMode == link || (IsLinkMode ? _linksScanned : _duplicatesScanned)) break;
            }
        }
        finally { IsBusy = false; }
    }

    private async Task ScanDuplicatesAsync()
    {
        var found = await _service.FindAsync();
        foreach (var g in found)
            Groups.Add(new DupGroup(g, RecomputeSelection));
        var entries = new List<object>(Groups.Count * 4);
        foreach (var g in Groups)
        {
            entries.Add(g);
            entries.AddRange(g.Rows);
        }
        _duplicateEntries = entries;
        _duplicatesScanned = true;
    }

    private async Task ScanLinksAsync()
    {
        var scan = await _service.FindReleaseCopiesAsync();
        _releases = scan.Releases;
        var rows = new List<LinkRow>();
        foreach (var song in scan.Songs)
            foreach (var other in song.Others)
                rows.Add(new LinkRow(song.Keep, other) { Changed = RecomputeSelection, MixedExplicit = song.MixedExplicit });

        // Albums are built from their own files: a release whose every own file is on the list
        // would no longer be listed once they all go. Its rows start unticked and say so, as do
        // the songs of a release tagged live (they may run into each other; no other sign of a
        // gapless album is read), and an explicit copy paired with an untagged one (the untagged
        // one may be the clean edit: the user looks before it goes).
        var emptied = ReleaseLinkMatcher.EmptiedReleases(rows.Select(r => r.Removed), _releases);
        foreach (var row in rows)
        {
            var gone = _releases.GetValueOrDefault(row.Removed.AlbumId);
            var kept = _releases.GetValueOrDefault(row.Kept.AlbumId);
            if (emptied.Contains(row.Removed.AlbumId))
                row.Note = L("DuplicateFinder.NoteLastFiles", gone?.Name ?? row.Removed.Album);
            else if (gone?.IsLive == true || kept?.IsLive == true)
                row.Note = L("DuplicateFinder.NoteLive");
            else if (row.MixedExplicit)
                row.Note = L("DuplicateFinder.NoteExplicit");
            row.SetLinkQuietly(string.IsNullOrEmpty(row.Note));
        }

        var entries = new List<object>(rows.Count + rows.Count / 2);
        foreach (var pair in rows
                     .GroupBy(r => (Kept: r.Kept.AlbumId, Gone: r.Removed.AlbumId))
                     .Select(g => new LinkPair(
                         _releases.GetValueOrDefault(g.Key.Kept)?.Name ?? g.First().Kept.Album,
                         _releases.GetValueOrDefault(g.Key.Gone)?.Name ?? g.First().Removed.Album,
                         g.First().Kept.PrimaryArtist, g.ToList()))
                     .OrderBy(p => p.Artist, StringComparer.CurrentCultureIgnoreCase)
                     .ThenBy(p => p.KeptRelease, StringComparer.CurrentCultureIgnoreCase)
                     .ThenBy(p => p.GoneRelease, StringComparer.CurrentCultureIgnoreCase))
        {
            LinkPairs.Add(pair);
            entries.Add(pair);
            entries.AddRange(pair.Rows);
        }
        _linkEntries = entries;
        _linksScanned = true;
    }

    /// <summary>Puts the shown mode's list, messages and count on the bound properties.</summary>
    private void ShowMode()
    {
        if (IsLinkMode)
        {
            Entries = _linkEntries;
            HasGroups = LinkPairs.Count > 0;
            ListMessage = _linksScanned ? L("DuplicateFinder.NoReleaseCopies") : L("DuplicateFinder.Scanning");
            StatusMessage = !_linksScanned || LinkPairs.Count == 0 ? ListMessage : Songs(LinkPairs.Sum(p => p.Rows.Count));
        }
        else
        {
            Entries = _duplicateEntries;
            HasGroups = Groups.Count > 0;
            ListMessage = _duplicatesScanned ? L("DuplicateFinder.NoneFound") : L("DuplicateFinder.Scanning");
            StatusMessage = !_duplicatesScanned || Groups.Count == 0
                ? ListMessage
                : Groups.Count == 1 ? L("DuplicateFinder.GroupsOne") : L("DuplicateFinder.GroupsMany", Groups.Count);
        }
        RecomputeSelection();
    }

    private void RecomputeSelection()
    {
        if (IsLinkMode)
        {
            var ticked = LinkPairs.SelectMany(p => p.Rows).Where(r => r.Link).ToList();
            SelectedCount = ticked.Count;
            LinkSummary = ticked.Count == 0
                ? string.Empty
                : L("DuplicateFinder.LinkSummary", Songs(ticked.Count), DupRow.FormatSize(ticked.Sum(r => r.Bytes)));
        }
        else
        {
            SelectedCount = Groups.Sum(g => g.Rows.Count(r => r.Delete));
        }
        HasSelection = SelectedCount > 0;
    }

    /// <summary>Link &amp; Save Space's Apply: after the question, the ticked copies go to the
    /// Recycle Bin (or Trash) and each release that had one lists the copy that stays at the
    /// same place; playlists follow to the kept copy.</summary>
    [RelayCommand]
    private async Task LinkSelected()
    {
        if (IsBusy || !IsLinkMode) return;
        var rows = LinkPairs.SelectMany(p => p.Rows).Where(r => r.Link).ToList();
        if (rows.Count == 0) return;

        var question = (OperatingSystem.IsWindows()
            ? L("DuplicateFinder.ConfirmRecycleBin", Files(rows.Count))
            : L("DuplicateFinder.ConfirmTrash", Files(rows.Count))) + "\n\n" + L("DuplicateFinder.ConfirmLinkNote");
        // The whole ticked set, not row by row: a release all of whose own files go is no longer listed.
        var emptied = ReleaseLinkMatcher.EmptiedReleases(rows.Select(r => r.Removed), _releases);
        if (emptied.Count > 0)
            question += "\n" + (emptied.Count == 1
                ? L("DuplicateFinder.ReleasesGoneOne", _releases.GetValueOrDefault(emptied.First())?.Name ?? string.Empty)
                : L("DuplicateFinder.ReleasesGoneMany", emptied.Count));
        if (!await Confirm(question)) return;

        var keptCopyOf = new Dictionary<Guid, Guid>();
        foreach (var r in rows) keptCopyOf[r.TrackId] = r.KeptId;

        DeleteLinkResult result;
        IsBusy = true;
        try
        {
            StatusMessage = ResultMessage = L("DuplicateFinder.Linking", Songs(rows.Count));
            result = await _service.DeleteAndLinkAsync(rows.Select(r => r.TrackId).ToList(), keptCopyOf, moveLyrics: true, carryExplicit: true);
            await RepointPlaylists(keptCopyOf);
        }
        finally { IsBusy = false; }

        _duplicatesScanned = false; // its copies may be gone too: the next look scans again
        await ScanAsync();
        StatusMessage = ResultMessage = L("DuplicateFinder.Linked", Songs(result.Linked), DupRow.FormatSize(result.FreedBytes));
    }

    [RelayCommand]
    private async Task DeleteSelected()
    {
        if (IsBusy || IsLinkMode || SelectedCount == 0) return;

        var ids = Groups.SelectMany(g => g.Rows).Where(r => r.Delete).Select(r => r.TrackId).ToList();
        if (ids.Count == 0) return;

        // Confirm before trashing. The rows arrive pre-ticked (every non-keep copy in
        // every group), so the Delete button was the only gate between opening the dialog
        // and deleting files across the whole library in one click.
        var question = OperatingSystem.IsWindows()
            ? L("DuplicateFinder.ConfirmRecycleBin", Files(ids.Count))
            : L("DuplicateFinder.ConfirmTrash", Files(ids.Count));
        var confirmed = await Confirm(question + "\n\n" + L("DuplicateFinder.ConfirmKeepNote"));
        if (!confirmed) return;

        // Each deleted copy's playlist places go to the copy its group keeps (the suggested
        // one when it is kept, else the first kept); a group deleted whole hands them nowhere.
        var keptCopyOf = new Dictionary<Guid, Guid>();
        foreach (var g in Groups)
        {
            var kept = g.Rows.Where(r => !r.Delete).OrderByDescending(r => r.IsSuggestedKeep).FirstOrDefault();
            if (kept == null) continue;
            foreach (var r in g.Rows.Where(r => r.Delete)) keptCopyOf[r.TrackId] = kept.TrackId;
        }

        IsBusy = true;
        StatusMessage = ResultMessage = L("DuplicateFinder.Deleting", Files(ids.Count));
        // A copy whose kept copy is on another release ("Album" and "Album (Deluxe Edition)"
        // group as one song) leaves that release listing the kept copy at its place, so the
        // edition does not lose the song; a copy kept on its own release links nothing.
        var n = (await _service.DeleteAndLinkAsync(ids, keptCopyOf, moveLyrics: false)).Trashed;
        await RepointPlaylists(keptCopyOf);
        IsBusy = false;

        _linksScanned = false; // its copies may be gone too: the next look scans again
        await ScanAsync();
        StatusMessage = ResultMessage = L("DuplicateFinder.Deleted", Files(n));
    }

    [RelayCommand]
    private void Close() => Closed?.Invoke(this, EventArgs.Empty);

    public sealed class DupGroup
    {
        public DupGroup(DuplicateGroup model, Action onChanged)
        {
            var first = model.Tracks[0];
            Title = first.Title;
            Artist = first.PrimaryArtist;
            CopiesText = L("DuplicateFinder.Copies", model.Tracks.Count);
            // Sample rate / bit depth only when they tell the copies apart; otherwise they
            // are the same number on every row. A lossy copy has no bit depth (0), which
            // alone is no difference worth a column.
            var showFormat = model.Tracks.Select(t => t.SampleRate).Where(r => r > 0).Distinct().Count() > 1
                          || model.Tracks.Select(t => t.BitsPerSample).Where(b => b > 0).Distinct().Count() > 1;
            foreach (var t in model.Tracks)
                Rows.Add(new DupRow(t, t.Id == model.SuggestedKeepId, showFormat) { Changed = onChanged });
        }

        public string Title { get; }
        public string Artist { get; }
        /// <summary>"2 copies".</summary>
        public string CopiesText { get; }
        public ObservableCollection<DupRow> Rows { get; } = new();
    }

    public partial class DupRow : ObservableObject
    {
        public DupRow(Track t, bool suggestedKeep, bool showFormat = false)
        {
            TrackId = t.Id;
            FileName = Path.GetFileName(t.FilePath);
            FilePathFull = t.FilePath;
            FolderPathFull = Path.GetDirectoryName(t.FilePath) ?? string.Empty;
            FolderPath = DisplayPath.MiddleEllipsis(FolderPathFull);
            Location = DisplayPath.MiddleEllipsis(t.FilePath, 80);
            Quality = BuildQuality(t, showFormat);
            IsSuggestedKeep = suggestedKeep;
            _delete = !suggestedKeep; // default: keep the best copy, delete the rest
        }

        public Guid TrackId { get; }
        public string FileName { get; }
        public string FolderPath { get; }
        public string FolderPathFull { get; }
        /// <summary>The whole file path, middle-ellipsized (start and file name stay readable).</summary>
        public string Location { get; }
        public string FilePathFull { get; }
        public string Quality { get; }
        /// <summary>The copy the matcher rates best (lossless, then depth/rate/bitrate/size).</summary>
        public bool IsSuggestedKeep { get; }

        [ObservableProperty] private bool _delete;

        /// <summary>The inverse of <see cref="Delete"/>: what the copy card toggles (checked = kept).</summary>
        public bool Keep
        {
            get => !Delete;
            set => Delete = !value;
        }

        public Action? Changed { get; set; }

        partial void OnDeleteChanged(bool value)
        {
            OnPropertyChanged(nameof(Keep));
            Changed?.Invoke();
        }

        internal static string BuildQuality(Track t, bool showFormat)
        {
            var parts = new List<string>();
            var codec = string.IsNullOrEmpty(t.CodecShortName)
                ? Path.GetExtension(t.FilePath).TrimStart('.').ToUpperInvariant()
                : t.CodecShortName;
            if (!string.IsNullOrEmpty(codec)) parts.Add(codec);
            if (t.Bitrate > 0) parts.Add($"{t.Bitrate} kbps");
            if (showFormat && t.SampleRate > 0)
                parts.Add(t.BitsPerSample > 0
                    ? $"{t.BitsPerSample}-bit {t.SampleRate / 1000.0:0.#} kHz"
                    : $"{t.SampleRate / 1000.0:0.#} kHz");
            parts.Add(FormatSize(t.FileSize));
            return string.Join(" · ", parts);
        }

        internal static string FormatSize(long bytes)
        {
            if (bytes >= 1_048_576) return $"{bytes / 1_048_576.0:F1} MB";
            if (bytes >= 1024) return $"{bytes / 1024.0:F0} KB";
            return $"{bytes} B";
        }
    }

    /// <summary>Link &amp; Save Space: one pair of releases ("Flex Musix ↔ FLXTRA"), the first keeping
    /// the files, the second listing them instead of its own copies.</summary>
    public sealed class LinkPair
    {
        public LinkPair(string keptRelease, string goneRelease, string artist, IReadOnlyList<LinkRow> rows)
        {
            KeptRelease = keptRelease;
            GoneRelease = goneRelease;
            Artist = artist;
            Rows = rows;
            CountText = Songs(rows.Count) + " · " + DupRow.FormatSize(rows.Sum(r => r.Bytes));
        }

        public string KeptRelease { get; }
        public string GoneRelease { get; }
        /// <summary>"Flex Musix ↔ FLXTRA".</summary>
        public string Title => KeptRelease + " ↔ " + GoneRelease;
        public string Artist { get; }
        /// <summary>"14 songs · 446 MB".</summary>
        public string CountText { get; }
        public IReadOnlyList<LinkRow> Rows { get; }
    }

    /// <summary>Link &amp; Save Space: one song, whose copy on the second release goes and whose
    /// copy on the first stays. Ticked (<see cref="Link"/>) = link it and free the space.</summary>
    public partial class LinkRow : ObservableObject
    {
        public LinkRow(Track kept, Track removed)
        {
            Kept = kept;
            Removed = removed;
            TrackId = removed.Id;
            KeptId = kept.Id;
            Title = removed.Title;
            Bytes = Math.Max(0, removed.FileSize);
            var showFormat = (kept.SampleRate > 0 && removed.SampleRate > 0 && kept.SampleRate != removed.SampleRate)
                             || (kept.BitsPerSample > 0 && removed.BitsPerSample > 0 && kept.BitsPerSample != removed.BitsPerSample);
            Detail = L("DuplicateFinder.LinkDetail", DupRow.BuildQuality(removed, showFormat), DupRow.BuildQuality(kept, showFormat));
            Paths = removed.FilePath + "\n→ " + kept.FilePath;
            _link = true;
        }

        internal Track Kept { get; }
        internal Track Removed { get; }
        /// <summary>The copy that goes.</summary>
        public Guid TrackId { get; }
        /// <summary>The copy that stays and is listed in its place.</summary>
        public Guid KeptId { get; }
        public string Title { get; }
        /// <summary>"Removes MP3 · 320 kbps · 7.1 MB · keeps FLAC · 1000 kbps · 30.0 MB".</summary>
        public string Detail { get; }
        /// <summary>Both files, for the tooltip.</summary>
        public string Paths { get; }
        /// <summary>The song pairs an explicit copy with an untagged one (<see cref="ReleaseCopies.MixedExplicit"/>).</summary>
        internal bool MixedExplicit { get; init; }
        /// <summary>The space the removed file takes.</summary>
        public long Bytes { get; }

        /// <summary>Why the row starts unticked (the release's last files, a live release); empty when it does not.</summary>
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(HasNote))]
        private string _note = string.Empty;
        public bool HasNote => !string.IsNullOrEmpty(Note);

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(KeepBoth))]
        private bool _link;

        /// <summary>The inverse of <see cref="Link"/>: both files stay.</summary>
        public bool KeepBoth => !Link;

        public Action? Changed { get; set; }

        /// <summary>The scan's default, set before anyone listens.</summary>
        internal void SetLinkQuietly(bool value)
        {
            var changed = Changed;
            Changed = null;
            Link = value;
            Changed = changed;
        }

        partial void OnLinkChanged(bool value) => Changed?.Invoke();
    }
}

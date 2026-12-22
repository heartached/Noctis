using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Noctis.Localization;
using Noctis.Models;

namespace Noctis.ViewModels;

public enum GenreRuleDialogMode { Rename, Merge }

/// <summary>A genre the Merge Into picker offers.</summary>
public sealed partial class GenreChoiceRow : ObservableObject
{
    public GenreChoiceRow(string name, int songCount)
    {
        Name = name;
        SongCount = songCount;
    }

    public string Name { get; }
    public int SongCount { get; }
    public string SongsText => Loc.Plural("Count.Songs", SongCount);

    [ObservableProperty] private bool _isSelected;
}

/// <summary>
/// The Genres page's Rename… and Merge Into… pop-up (Discord, Halil 12-17), in the pill dialog
/// look of Move to Album. Rename: a name field; a name that is already a genre (as Noctis shows
/// it) makes it a merge, said in the footer and on the button before anything happens. Merge
/// Into: the other genres, searchable, one picked. <see cref="Result"/> holds the name chosen;
/// <see cref="GenreRuleActions"/> turns it into a rule.
/// </summary>
public sealed partial class GenreRuleDialogViewModel : ViewModelBase
{
    private readonly IReadOnlyList<GenreChoiceRow> _all;

    public GenreRuleDialogViewModel(GenreRuleDialogMode mode, string genre, IReadOnlyList<GenreChoiceRow> others)
    {
        Mode = mode;
        Genre = genre;
        _all = others;
        _newName = mode == GenreRuleDialogMode.Rename ? genre : string.Empty;
        _rows = others;
    }

    public GenreRuleDialogMode Mode { get; }
    public bool IsRename => Mode == GenreRuleDialogMode.Rename;
    public bool IsMerge => Mode == GenreRuleDialogMode.Merge;

    /// <summary>The genre being renamed or merged, as shown.</summary>
    public string Genre { get; }

    public string TitleText => Loc.T(IsRename ? "Genres.RenameTitle" : "Genres.MergeTitle", Genre);
    public string SubtitleText => Loc.T("Genres.RuleSubtitle");

    // ── Rename ──

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ExistingName), nameof(IsMergeByName), nameof(ConfirmText), nameof(ConfirmButtonText), nameof(CanConfirm))]
    [NotifyCanExecuteChangedFor(nameof(ConfirmCommand))]
    private string _newName;

    /// <summary>The genre the typed name already is (as shown, an old name leads to where it
    /// shows now), or null: the rename is then a merge into it.</summary>
    public string? ExistingName
    {
        get
        {
            if (!IsRename) return null;
            var name = NewName?.Trim() ?? string.Empty;
            if (name.Length == 0) return null;
            var shown = GenreRules.Shown(name);
            if (GenreRules.SameName(shown, Genre)) return null;
            return _all.FirstOrDefault(r => GenreRules.SameName(r.Name, shown))?.Name;
        }
    }

    public bool IsMergeByName => ExistingName != null;

    // ── Merge Into ──

    [ObservableProperty] private string _searchText = string.Empty;
    [ObservableProperty] private IReadOnlyList<GenreChoiceRow> _rows;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConfirmText), nameof(CanConfirm))]
    [NotifyCanExecuteChangedFor(nameof(ConfirmCommand))]
    private GenreChoiceRow? _selected;

    public bool HasRows => Rows.Count > 0;

    partial void OnRowsChanged(IReadOnlyList<GenreChoiceRow> value) => OnPropertyChanged(nameof(HasRows));

    partial void OnSearchTextChanged(string value)
    {
        var q = value?.Trim() ?? string.Empty;
        Rows = q.Length == 0
            ? _all
            : _all.Where(r => Helpers.SearchText.Matches(r.Name, q)).ToList();
    }

    [RelayCommand]
    private void Select(GenreChoiceRow? row)
    {
        if (row == null) return;
        foreach (var r in _all) r.IsSelected = ReferenceEquals(r, row);
        Selected = row;
    }

    // ── Footer ──

    /// <summary>What the button does, said before it is pressed.</summary>
    public string ConfirmText
    {
        get
        {
            if (IsMerge)
                return Selected == null ? Loc.T("Genres.MergePick") : Loc.T("Genres.MergeExplain", Genre, Selected.Name);
            var name = NewName?.Trim() ?? string.Empty;
            if (ExistingName is { } existing) return Loc.T("Genres.RenameIsMerge", Genre, existing);
            return name.Length == 0 ? string.Empty : Loc.T("Genres.RenameExplain", Genre, name);
        }
    }

    public string ConfirmButtonText => Loc.T(IsMerge || IsMergeByName ? "Genres.MergeButton" : "Genres.RenameButton");

    public bool CanConfirm => IsMerge
        ? Selected != null
        : (NewName?.Trim() ?? string.Empty) is { Length: > 0 } n && !string.Equals(n, Genre, StringComparison.Ordinal);

    /// <summary>The name chosen; null until confirmed.</summary>
    public string? Result { get; private set; }

    /// <summary>Confirmed as a merge (Merge Into, or a rename onto an existing genre).</summary>
    public bool ResultIsMerge { get; private set; }

    public event EventHandler? CloseRequested;

    [RelayCommand(CanExecute = nameof(CanConfirm))]
    private void Confirm()
    {
        if (!CanConfirm) return;
        // A rename onto a genre that exists takes that genre's spelling ("hip-hop" → Hip-Hop).
        Result = IsMerge ? Selected!.Name : ExistingName ?? NewName.Trim();
        ResultIsMerge = IsMerge || IsMergeByName;
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void Cancel() => CloseRequested?.Invoke(this, EventArgs.Empty);
}

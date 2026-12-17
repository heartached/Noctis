using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Noctis.Localization;
using Noctis.Models;

namespace Noctis.ViewModels;

/// <summary>One genre rename or merge as Settings lists it ("Hip Hop → Hip-Hop").</summary>
public sealed record GenreAliasRow(string From, string To)
{
    public string Text => $"{From} → {To}";
}

/// <summary>
/// Settings › Library, beside Genre Tag Separators (Discord, Halil 12-17): the one-click "/"
/// separator, "Ignore Hyphens and Spaces in Genres" (<see cref="GenreRules.MergeSpellings"/>) and
/// the genre renames and merges made on the Genres page (<see cref="GenreRules"/>), each
/// removable, with Reset. Saved, reset, exported and imported with the other settings
/// (<see cref="AppSettings.GenreAliases"/>, <see cref="AppSettings.MergeGenreSpellings"/>).
/// Read-time only like the separators: a change regroups at once and never touches a file.
/// </summary>
public partial class SettingsViewModel
{
    private bool _loadingGenreRules;

    /// <summary>The renames and merges, oldest first.</summary>
    public ObservableCollection<GenreAliasRow> GenreAliasRows { get; } = new();

    public bool HasGenreAliases => GenreAliasRows.Count > 0;

    /// <summary>"Ignore Hyphens and Spaces in Genres": Hip-Hop, Hip Hop and hip hop are one genre.</summary>
    [ObservableProperty] private bool _mergeGenreSpellings;

    partial void OnMergeGenreSpellingsChanged(bool value)
    {
        if (!_loadingGenreRules) ApplyGenreRules();
    }

    /// <summary>"/" is not a genre separator yet: the one-click "Add /" shows.</summary>
    public bool CanAddSlashGenreSeparator =>
        !GenreTagSeparators.Any(s => string.Equals(s, "/", StringComparison.Ordinal));

    [RelayCommand]
    private void AddSlashGenreSeparator()
    {
        if (!CanAddSlashGenreSeparator) return;
        GenreTagSeparators.Add("/");
        ApplyGenreSeparators();
    }

    /// <summary>The rules as saved (and as <see cref="GenreRules"/> applies them).</summary>
    internal IReadOnlyList<GenreAlias> CurrentGenreAliases =>
        GenreAliasRows.Select(r => new GenreAlias(r.From, r.To)).ToList();

    /// <summary>Replaces the rules (the Genres page's Rename, Merge Into and Undo; Settings'
    /// Remove and Reset): one regroup, saved.</summary>
    internal void SetGenreAliases(IEnumerable<GenreAlias> aliases)
    {
        var normalized = GenreRules.Normalize(aliases, MergeGenreSpellings);
        GenreAliasRows.Clear();
        foreach (var a in normalized) GenreAliasRows.Add(new GenreAliasRow(a.From, a.To));
        OnPropertyChanged(nameof(HasGenreAliases));
        ApplyGenreRules();
    }

    [RelayCommand]
    private void RemoveGenreAlias(GenreAliasRow? row)
    {
        if (row == null || !GenreAliasRows.Contains(row)) return;
        SetGenreAliases(GenreAliasRows.Where(r => r != row).Select(r => new GenreAlias(r.From, r.To)));
    }

    [RelayCommand]
    private void ResetGenreAliases()
    {
        if (GenreAliasRows.Count == 0) return;
        SetGenreAliases(Array.Empty<GenreAlias>());
    }

    /// <summary>Settings load and Reset All: the list and the switch, one apply at the end.</summary>
    private void LoadGenreRules(AppSettings s)
    {
        _loadingGenreRules = true;
        try { MergeGenreSpellings = s.MergeGenreSpellings; }
        finally { _loadingGenreRules = false; }
        SetGenreAliases(s.GenreAliases ?? new List<GenreAlias>());
    }

    private void SaveGenreRules(AppSettings s)
    {
        s.GenreAliases = CurrentGenreAliases.ToList();
        s.MergeGenreSpellings = MergeGenreSpellings;
    }

    /// <summary>
    /// Pushes the rules into <see cref="GenreRules"/>. Like the separators they apply when genres
    /// are read, so a change needs the library indexes rebuilt (every genre list listens to
    /// LibraryUpdated) and the visible genre lines raised. With one spelling on, the spellings
    /// are picked first, so the song rows raised here already show them.
    /// </summary>
    private void ApplyGenreRules()
    {
        var before = GenreRules.Version;
        GenreRules.Configure(CurrentGenreAliases, MergeGenreSpellings);
        if (_suspendSettingPersistence) return;
        _ = SaveAsync();
        if (GenreRules.Version == before) return;
        if (MergeGenreSpellings) GenreRules.UpdateSpellings(_library.Tracks);
        _library.NotifyMetadataChanged();
        NotifyGenreLines();
        SetScanStatus(Loc.T("Settings.RegroupingGenres"), autoClear: true);
    }
}

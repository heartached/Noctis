using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;

namespace Noctis.ViewModels;

/// <summary>
/// Rename…, Merge Into… and Undo on a genre (Discord, Halil 12-17), shared by the Genres page's
/// right-click menu and the genre page's "…": the pop-up (<see cref="GenreRuleDialogViewModel"/>),
/// then the rule (<see cref="GenreRules.WithRule"/>) saved through Settings, which regroups the
/// library; the pill above the island says what happened. Rules only: no file is written.
/// </summary>
public sealed class GenreRuleActions
{
    private readonly SettingsViewModel _settings;
    private readonly ILibraryService _library;
    private readonly PlayerViewModel? _player;

    public GenreRuleActions(SettingsViewModel settings, ILibraryService library, PlayerViewModel? player)
    {
        _settings = settings;
        _library = library;
        _player = player;
    }

    /// <summary>Shows the pop-up and returns once it is closed (the view layer sets it; tests answer it).</summary>
    public Func<GenreRuleDialogViewModel, Task> ShowDialog { get; set; } = _ => Task.CompletedTask;

    /// <summary>Unknown (the untagged songs) is no genre to rename.</summary>
    public static bool CanEdit(string? genre) => !string.IsNullOrWhiteSpace(genre) && !GenreRow.IsUnknownKey(genre);

    /// <summary>The genre shown comes from a rule: Undo takes the newest back.</summary>
    public static bool CanUndo(string? genre) => CanEdit(genre) && GenreRules.HasRuleInto(genre);

    /// <summary>"Undo “Hip Hop → Hip-Hop”" for the menu, or empty.</summary>
    public static string UndoText(string? genre)
        => CanEdit(genre) && GenreRules.LastRuleInto(genre) is { } rule
            ? Loc.T("Genres.UndoRule", $"{rule.From} → {rule.To}")
            : string.Empty;

    /// <summary>Rename…: the name the genre shows as afterwards, or null when cancelled.</summary>
    public Task<string?> RenameAsync(string genre) => RunAsync(GenreRuleDialogMode.Rename, genre);

    /// <summary>Merge Into…: the genre it now shows under, or null when cancelled.</summary>
    public Task<string?> MergeAsync(string genre) => RunAsync(GenreRuleDialogMode.Merge, genre);

    private async Task<string?> RunAsync(GenreRuleDialogMode mode, string genre)
    {
        if (!CanEdit(genre)) return null;
        var vm = new GenreRuleDialogViewModel(mode, genre, Choices(genre));
        await ShowDialog(vm);
        return vm.Result is { } to ? Apply(genre, to, vm.ResultIsMerge) : null;
    }

    /// <summary>Adds "<paramref name="from"/> shows as <paramref name="to"/>" and says so.
    /// Returns the name it shows as now.</summary>
    internal string Apply(string from, string to, bool merge)
    {
        _settings.SetGenreAliases(GenreRules.WithRule(_settings.CurrentGenreAliases, from, to));
        var shown = GenreRules.Shown(to);
        _player?.ShowToast(Loc.T(merge ? "Genres.MergedToast" : "Genres.RenamedToast"), $"{from} → {shown}");
        return shown;
    }

    /// <summary>Takes back the newest rule into <paramref name="genre"/>; the rule taken back, or null.</summary>
    public GenreAlias? Undo(string genre)
    {
        if (!CanEdit(genre)) return null;
        var list = GenreRules.WithoutLastRuleInto(_settings.CurrentGenreAliases, genre, out var removed);
        if (removed == null) return null;
        _settings.SetGenreAliases(list);
        _player?.ShowToast(Loc.T("Genres.UndoneToast"), $"{removed.From} → {removed.To}");
        return removed;
    }

    /// <summary>The genres to merge into: every shown genre but this one and Unknown, A→Z.</summary>
    internal List<GenreChoiceRow> Choices(string genre)
        => GenresViewModel.BuildRows(_library.Albums.ToList(), coverStamps: false)
            .Where(r => !r.IsUnknown && !GenreRules.SameName(r.Name, genre))
            .OrderBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(r => new GenreChoiceRow(r.Name, r.SongCount))
            .ToList();
}

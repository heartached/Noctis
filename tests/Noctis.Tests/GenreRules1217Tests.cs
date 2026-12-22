using System.Collections.Specialized;
using System.Diagnostics;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Helpers;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Discord (Halil, 12-17) "Genres page: add quick Rename / Merge &amp; alias tools to clean messy
/// tags": Hip-Hop, Hip Hop, Hip-Hop/Rap and Rap/Hip-Hop were separate genres, and the Genres page
/// offered only Play and Shuffle. Renames and merges are rules inside Noctis (<see cref="GenreRules"/>),
/// applied where every genre is read (<see cref="GenreSeparators"/>), reversible, never written to
/// a file; plus a one-click "/" separator and "Ignore Hyphens and Spaces in Genres". Process-wide
/// configuration: runs in the non-parallel genre collection and always puts the defaults back.
/// </summary>
[Collection("GenreSeparators global configuration")]
public class GenreRules1217Tests : IDisposable
{
    private readonly ITestOutputHelper _o;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "NoctisTests", "genrerules-" + Guid.NewGuid().ToString("N"));

    public GenreRules1217Tests(ITestOutputHelper o)
    {
        _o = o;
        GenreSeparators.ResetToDefaults();
        GenreRules.Reset();
    }

    public void Dispose()
    {
        GenreSeparators.ResetToDefaults();
        GenreRules.Reset();
        try { Directory.Delete(_root, true); } catch { }
    }

    private static List<GenreAlias> Rules(params (string From, string To)[] rules)
        => rules.Select(r => new GenreAlias(r.From, r.To)).ToList();

    private static Track Song(string genre, string title = "s") => new() { Id = Guid.NewGuid(), Title = title, Genre = genre, Duration = TimeSpan.FromMinutes(3) };

    // ── Rule application ──

    [Fact]
    public void Rename_ShowsTheNewName_EverywhereGenresAreRead_AndTheOldNameStillFindsTheSongs()
    {
        GenreRules.Configure(Rules(("Rap", "Hip-Hop")), mergeSpellings: false);

        Assert.Equal(new[] { "Hip-Hop", "Rock" }, Track.SplitGenres("rap; Rock"));
        Assert.Equal(new[] { "Hip-Hop" }, Track.SplitGenres("Rap; Hip-Hop"));     // one genre, not two
        Assert.Equal("Hip-Hop · Rock", Track.DotGenres("RAP, Rock"));            // ignores case
        Assert.Equal("Hip-Hop · Rock", Song("Rap, Rock").GenreDisplay);
        Assert.True(Track.SharesGenre(new[] { "Hip-Hop" }, "Rap"));
        Assert.True(Track.SharesGenre(new[] { "Rap" }, "Hip-Hop"));              // an old name (radio seed, play source)
        Assert.True(GenresViewModel.TrackHasGenre(Song("Rap"), "Hip-Hop"));
        Assert.True(GenresViewModel.TrackHasGenre(Song("Hip-Hop"), "Rap"));
        Assert.False(GenresViewModel.TrackHasGenre(Song("Rock"), "Rap"));

        // The file's own names: what tag dialogs show and offer.
        Assert.Equal(new[] { "Rap", "Rock" }, Track.SplitTaggedGenres("Rap; Rock"));
        Assert.Equal("Rap · Rock", Track.DotTaggedGenres("Rap, Rock"));
        Assert.Equal("Rap; Rock", Track.NormalizeGenre("Rap; Rock"));
        Assert.Equal(new[] { "Rap", "Rock" }, Track.SplitStoredGenres("Rap; Rock"));

        // Search: the shown name finds the song tagged with the old one; the tag still matches too.
        var rap = Song("Rap", "Song A");
        Assert.True(SearchQuery.Parse("genre:Hip-Hop").Matches(rap));
        Assert.True(SearchQuery.Parse("hip-hop").Matches(rap));
        Assert.True(SearchQuery.Parse("genre:rap").Matches(rap));
        Assert.False(SearchQuery.Parse("genre:Jazz").Matches(rap));
    }

    [Fact]
    public void Rules_Chain_NeverLoop_AndPeelBackOneStepAtATime()
    {
        // A→B, later B→C: A shows C.
        var list = GenreRules.WithRule(Array.Empty<GenreAlias>(), "A", "B");
        GenreRules.Configure(list, false);
        list = GenreRules.WithRule(list, "B", "C");
        GenreRules.Configure(list, false);
        Assert.Equal(new[] { "C" }, Track.SplitGenres("a; B; c"));
        Assert.True(GenreRules.HasRuleInto("C"));

        // Undo on C takes back B→C: A and B show B again.
        list = GenreRules.WithoutLastRuleInto(list, "C", out var removed).ToList();
        Assert.Equal(("B", "C"), (removed!.From, removed.To));
        GenreRules.Configure(list, false);
        Assert.Equal(new[] { "B", "C" }, Track.SplitGenres("A; B; C"));

        // Renaming B back to A (B→A while A→B exists) never loops: A's link out goes, B shows A.
        list = GenreRules.WithRule(list, "B", "A").ToList();
        GenreRules.Configure(list, false);
        Assert.Equal(new[] { ("B", "A") }, GenreRules.Aliases.Select(a => (a.From, a.To)));
        Assert.Equal(new[] { "A" }, Track.SplitGenres("A; B"));

        // A hand-edited loop in settings.json is dropped, not followed forever.
        GenreRules.Configure(Rules(("X", "Y"), ("Y", "Z"), ("Z", "X")), false);
        Assert.Equal(new[] { ("X", "Y"), ("Y", "Z") }, GenreRules.Aliases.Select(a => (a.From, a.To)));
        Assert.Equal(new[] { "Z" }, Track.SplitGenres("X; Y; Z"));

        // A case-only rename is allowed and is no loop.
        GenreRules.Configure(GenreRules.WithRule(Array.Empty<GenreAlias>(), "rock", "Rock"), false);
        Assert.Equal(new[] { "Rock" }, Track.SplitGenres("rock; ROCK"));
        Assert.Same(Array.Empty<GenreAlias>(), GenreRules.WithRule(Array.Empty<GenreAlias>(), "Rock", "Rock"));
    }

    [Fact]
    public void IgnoreHyphensAndSpaces_OneGenreInTheSpellingMostSongsUse_SameAfterARestart()
    {
        var tracks = new List<Track>();
        for (var i = 0; i < 3; i++) tracks.Add(Song("Hip Hop"));
        tracks.Add(Song("Hip-Hop"));
        tracks.Add(Song("hip hop, Rock"));
        tracks.Add(Song("HIPHOP"));
        tracks.Add(Song("Lo-Fi"));
        tracks.Add(Song("Lo Fi"));

        // Off by default: Hip Hop, Hip-Hop and HIPHOP are three genres.
        Assert.Equal(3, tracks.SelectMany(t => Track.SplitGenres(t.Genre)).Distinct(StringComparer.OrdinalIgnoreCase).Count(g => g.StartsWith("h", StringComparison.OrdinalIgnoreCase)));

        GenreRules.Configure(null, mergeSpellings: true);
        // Before the spellings are picked they already group as one.
        Assert.Equal(new[] { "Hip-Hop" }, Track.SplitGenres("Hip-Hop; hip hop"));
        GenreRules.UpdateSpellings(tracks);
        Assert.Equal(new[] { "Hip Hop", "Rock" }, Track.SplitGenres("hip-hop; rock"));
        Assert.Equal("Hip Hop", GenreRules.Shown("HIPHOP"));
        // A tie (one song each) goes to the first spelling in ordinal order, so it never flips.
        Assert.Equal("Lo Fi", GenreRules.Shown("lo-fi"));
        Assert.True(GenresViewModel.TrackHasGenre(Song("HipHop"), "Hip Hop"));

        var album = new Album { Id = Guid.NewGuid(), Name = "A", Artist = "A", Tracks = tracks };
        var rows = GenresViewModel.BuildRows(new[] { album });
        Assert.Equal(new[] { ("Hip Hop", 6), ("Lo Fi", 2), ("Rock", 1) }, rows.Select(r => (r.Name, r.SongCount)));

        // A restart: same library, same pick.
        GenreRules.Reset();
        GenreRules.Configure(Array.Empty<GenreAlias>(), true);
        tracks.Reverse();
        GenreRules.UpdateSpellings(tracks);
        Assert.Equal("Hip Hop", GenreRules.Shown("hip-hop"));
        Assert.Equal("Lo Fi", GenreRules.Shown("Lo-Fi"));

        // A rename follows every spelling.
        GenreRules.Configure(GenreRules.WithRule(GenreRules.Aliases, "Hip Hop", "Rap"), true);
        GenreRules.UpdateSpellings(tracks);
        Assert.Equal(new[] { "Rap" }, Track.SplitGenres("Hip-Hop; hiphop"));
    }

    [Fact]
    public void SlashSeparator_SplitsHipHopRap_ButKeepsSingerSongwriterWhole()
    {
        GenreSeparators.Configure(new[] { ",", "/" });
        Assert.Equal(new[] { "Hip-Hop", "Rap" }, Track.SplitGenres("Hip-Hop/Rap"));
        Assert.Equal(new[] { "Rap", "Hip-Hop" }, Track.SplitGenres("Rap/Hip-Hop"));
        Assert.Equal(new[] { "Singer/Songwriter", "Folk" }, Track.SplitGenres("Singer/Songwriter/Folk"));
        Assert.Equal(new[] { "singer / songwriter" }, Track.SplitGenres("singer / songwriter"));

        // Halil's four spellings: "/" and one merge make them one genre.
        GenreRules.Configure(Rules(("Rap", "Hip-Hop")), mergeSpellings: true);
        GenreRules.UpdateSpellings(new[] { Song("Hip-Hop"), Song("Hip-Hop"), Song("Hip Hop") });
        foreach (var tag in new[] { "Hip-Hop", "Hip Hop", "Hip-Hop/Rap", "Rap/Hip-Hop" })
            Assert.Equal(new[] { "Hip-Hop" }, Track.SplitGenres(tag));
    }

    // ── Smart playlists, play sources ──

    [Fact]
    public void SmartPlaylist_NamingTheOldGenre_KeepsWorking()
    {
        var rap = Song("Rap", "a");
        var hiphop = Song("Hip-Hop", "b");
        var rock = Song("Rock", "c");
        var playlist = new Playlist { IsSmartPlaylist = true, MatchAll = true };
        playlist.Rules = new() { new SmartPlaylistRule { Field = RuleField.Genre, Operator = RuleOperator.Equals, Value = "Rap" } };
        Assert.Equal(new[] { rap }, SmartPlaylistEvaluator.Evaluate(playlist, new[] { rap, hiphop, rock }));

        GenreRules.Configure(Rules(("Rap", "Hip-Hop")), false);
        // "is Rap" now takes the whole genre Rap shows under, as the genre page does.
        Assert.Equal(new[] { rap, hiphop }, SmartPlaylistEvaluator.Evaluate(playlist, new[] { rap, hiphop, rock }));
        playlist.Rules = new() { new SmartPlaylistRule { Field = RuleField.Genre, Operator = RuleOperator.Equals, Value = "Hip-Hop" } };
        Assert.Equal(new[] { rap, hiphop }, SmartPlaylistEvaluator.Evaluate(playlist, new[] { rap, hiphop, rock }));
        playlist.Rules = new() { new SmartPlaylistRule { Field = RuleField.Genre, Operator = RuleOperator.DoesNotContain, Value = "hip" } };
        Assert.Equal(new[] { rock }, SmartPlaylistEvaluator.Evaluate(playlist, new[] { rap, hiphop, rock }));

        // Radio / Autoplay / mixes: a seed's genres and the old name share.
        Assert.True(Track.SharesGenre(Track.SplitGenres(rap.Genre), hiphop.Genre));
        Assert.Equal(new[] { rap, hiphop }, GenresViewModel.TracksInGenre(new[] { new Album { Id = Guid.NewGuid(), Name = "x", Artist = "x", Tracks = new() { rap, hiphop, rock } } }, "Rap"));
    }

    // ── Settings ──

    private sealed class NoOpPlayHistoryService : IPlayHistoryService
    {
        public IReadOnlyList<PlayHistoryEvent> Events => Array.Empty<PlayHistoryEvent>();
        public Task PreloadAsync() => Task.CompletedTask;
        public void RecordPlay(Track track) { }
        public void RecordSkip(Track track) { }
        public Task FlushAsync() => Task.CompletedTask;
    }

    private SettingsViewModel CreateSettings(FakeLibraryService? library = null) => new(
        new PersistenceService(_root), library ?? new FakeLibraryService(), new NoOpPlayHistoryService());

    [AvaloniaFact]
    public async Task Settings_SaveLoadResetExport_RoundTrip()
    {
        Directory.CreateDirectory(_root);
        var library = new FakeLibraryService();
        var vm = CreateSettings(library);
        await vm.LoadAsync();
        Assert.Empty(vm.GenreAliasRows);
        Assert.False(vm.MergeGenreSpellings);
        Assert.True(vm.CanAddSlashGenreSeparator);
        var regroups = library.MetadataChangedCount;

        // The one-click "/" (gone once "/" is in the list).
        vm.AddSlashGenreSeparatorCommand.Execute(null);
        Assert.Equal(new[] { ",", "/" }, vm.GenreTagSeparators);
        Assert.False(vm.CanAddSlashGenreSeparator);

        vm.SetGenreAliases(Rules(("Rap", "Hip-Hop"), ("Hip Hop", "Hip-Hop")));
        vm.MergeGenreSpellings = true;
        Assert.True(library.MetadataChangedCount >= regroups + 3);
        Assert.Equal(new[] { "Rap → Hip-Hop", "Hip Hop → Hip-Hop" }, vm.GenreAliasRows.Select(r => r.Text));
        Assert.True(GenreRules.MergeSpellings);
        await vm.SaveAsync();

        var reloaded = CreateSettings();
        GenreRules.Reset();
        await reloaded.LoadAsync();
        Assert.Equal(new[] { "Rap → Hip-Hop", "Hip Hop → Hip-Hop" }, reloaded.GenreAliasRows.Select(r => r.Text));
        Assert.True(reloaded.MergeGenreSpellings);
        Assert.Equal(new[] { "Hip-Hop" }, Track.SplitGenres("Rap"));

        // Export carries both; the phone reads the same settings into the same rules.
        var exported = JsonNode.Parse(SettingsTransfer.Export(reloaded.GetSettings(), "test"))!;
        Assert.Equal("Rap", (string?)exported["settings"]!["genreAliases"]?[0]?["from"] ?? (string?)exported["settings"]!["GenreAliases"]?[0]?["From"]);
        GenreRules.Reset();
        Noctis.Mobile.ViewModels.GenreSeparatorsViewModel.ApplySaved(reloaded.GetSettings());
        Assert.Equal(new[] { "Hip-Hop" }, Track.SplitGenres("Rap"));
        Assert.True(GenreRules.MergeSpellings);

        // Remove one, then Reset clears them all.
        reloaded.RemoveGenreAliasCommand.Execute(reloaded.GenreAliasRows[0]);
        Assert.Equal(new[] { "Rap" }, Track.SplitGenres("Rap"));
        reloaded.ResetGenreAliasesCommand.Execute(null);
        Assert.Empty(reloaded.GenreAliasRows);
        Assert.Empty(GenreRules.Aliases);

        // Reset Settings puts the switch back off and the rules away.
        reloaded.SetGenreAliases(Rules(("Rap", "Hip-Hop")));
        reloaded.ResetSettingsToDefaults(new AppSettings());
        Assert.Empty(reloaded.GenreAliasRows);
        Assert.False(reloaded.MergeGenreSpellings);
        Assert.False(GenreRules.MergeSpellings);
        Assert.Equal(new[] { "Rap" }, Track.SplitGenres("Rap"));
    }

    // ── The Genres page: Rename, rename onto an existing genre, Merge Into, Undo ──

    private static FakeLibraryService Library(params (string Genre, int Songs)[] genres)
    {
        var lib = new FakeLibraryService();
        var albums = new List<Album>();
        foreach (var (genre, songs) in genres)
        {
            var album = new Album { Id = Guid.NewGuid(), Name = genre + " album", Artist = "Artist " + genre };
            for (var i = 0; i < songs; i++)
            {
                var t = new Track { Id = Guid.NewGuid(), Title = $"{genre} {i}", Genre = genre, Album = album.Name, AlbumId = album.Id, Artist = album.Artist, Duration = TimeSpan.FromMinutes(3), TrackNumber = i + 1 };
                album.Tracks.Add(t);
                lib.TrackList.Add(t);
            }
            albums.Add(album);
        }
        lib.Albums = albums;
        return lib;
    }

    private static PlayerViewModel Player(FakeLibraryService lib) =>
        new(new FakeAudioPlayer(), lib, new TestPersistenceService(), new FakeAnimatedCoverService());

    private static async Task PumpUntil(Func<bool> condition, int budgetMs = 10000)
    {
        var deadline = Environment.TickCount64 + budgetMs;
        while (Environment.TickCount64 < deadline && !condition())
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            await Task.Delay(5);
        }
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public async Task RenameOntoAnExistingGenre_SaysItMergesFirst_ThenMerges_AndUndoBringsItBack()
    {
        Directory.CreateDirectory(_root);
        var lib = Library(("Hip-Hop", 3), ("Hip Hop", 2), ("Rock", 1));
        var settings = CreateSettings(lib);
        await settings.LoadAsync();
        var player = Player(lib);
        var toasts = new List<PlayerToast>();
        player.ToastRequested += (_, t) => toasts.Add(t);
        var actions = new GenreRuleActions(settings, lib, player);

        // The pop-up: typing a name that exists turns Rename into Merge before anything happens.
        GenreRuleDialogViewModel? shown = null;
        actions.ShowDialog = vm =>
        {
            shown = vm;
            Assert.True(vm.IsRename);
            Assert.Equal("Hip Hop", vm.NewName);
            Assert.False(vm.CanConfirm); // the same name: nothing to do
            vm.NewName = "Hip Hop Music";
            Assert.Null(vm.ExistingName);
            Assert.Equal(Noctis.Localization.Loc.T("Genres.RenameButton"), vm.ConfirmButtonText);
            vm.NewName = "hip-hop";
            Assert.Equal("Hip-Hop", vm.ExistingName);
            Assert.Equal(Noctis.Localization.Loc.T("Genres.MergeButton"), vm.ConfirmButtonText);
            Assert.Equal(Noctis.Localization.Loc.T("Genres.RenameIsMerge", "Hip Hop", "Hip-Hop"), vm.ConfirmText);
            vm.ConfirmCommand.Execute(null);
            return Task.CompletedTask;
        };
        var result = await actions.RenameAsync("Hip Hop");
        Assert.NotNull(shown);
        Assert.Equal("Hip-Hop", result); // the existing genre's own spelling
        Assert.True(shown!.ResultIsMerge);
        var rows = GenresViewModel.BuildRows(lib.Albums);
        Assert.Equal(new[] { ("Hip-Hop", 5), ("Rock", 1) }, rows.Select(r => (r.Name, r.SongCount)));
        Assert.Equal(Noctis.Localization.Loc.T("Genres.MergedToast"), toasts[^1].Headline);
        Assert.True(GenreRuleActions.CanUndo("Hip-Hop"));
        Assert.False(GenreRuleActions.CanUndo("Rock"));
        Assert.False(GenreRuleActions.CanEdit(GenreRow.UnknownKey));

        // The files' genres are what they were.
        Assert.Equal(2, lib.TrackList.Count(t => t.Genre == "Hip Hop"));

        // Undo: Hip Hop is its own genre again.
        Assert.Equal(("Hip Hop", "Hip-Hop"), actions.Undo("Hip-Hop") is { } r ? (r.From, r.To) : default);
        rows = GenresViewModel.BuildRows(lib.Albums);
        Assert.Equal(new[] { "Hip Hop", "Hip-Hop", "Rock" }, rows.Select(r => r.Name).OrderBy(n => n, StringComparer.Ordinal));
        Assert.False(GenreRuleActions.CanUndo("Hip-Hop"));

        // Merge Into: a searchable list of the other genres.
        actions.ShowDialog = vm =>
        {
            Assert.True(vm.IsMerge);
            Assert.Equal(new[] { "Hip-Hop", "Rock" }, vm.Rows.Select(r => r.Name));
            Assert.False(vm.CanConfirm);
            vm.SearchText = "ro";
            Assert.Equal(new[] { "Rock" }, vm.Rows.Select(r => r.Name));
            vm.SelectCommand.Execute(vm.Rows[0]);
            Assert.Equal(Noctis.Localization.Loc.T("Genres.MergeExplain", "Hip Hop", "Rock"), vm.ConfirmText);
            vm.ConfirmCommand.Execute(null);
            return Task.CompletedTask;
        };
        Assert.Equal("Rock", await actions.MergeAsync("Hip Hop"));
        Assert.Equal(new[] { ("Hip-Hop", 3), ("Rock", 3) }, GenresViewModel.BuildRows(lib.Albums).Select(r => (r.Name, r.SongCount)));

        // Cancelled: nothing changes.
        actions.ShowDialog = vm => { vm.CancelCommand.Execute(null); return Task.CompletedTask; };
        Assert.Null(await actions.RenameAsync("Rock"));
        Assert.Single(GenreRules.Aliases);
    }

    [AvaloniaFact]
    public async Task GenrePage_FollowsItsNewName_AndAnOldNameOpensTheGenreItShowsAsNow()
    {
        Directory.CreateDirectory(_root);
        var lib = Library(("Rap", 2), ("Rock", 1));
        var settings = CreateSettings(lib);
        await settings.LoadAsync();
        var player = Player(lib);
        var actions = new GenreRuleActions(settings, lib, player)
        {
            ShowDialog = vm => { vm.NewName = "Hip-Hop"; vm.ConfirmCommand.Execute(null); return Task.CompletedTask; },
        };
        using var page = new GenreDetailViewModel("Rap", lib, player) { RuleActions = actions };
        await PumpUntil(() => page.SongCount == 2);
        Assert.True(page.CanEditGenre);
        Assert.False(page.CanUndoGenreRule);

        await page.RenameGenreCommand.ExecuteAsync(null);
        await PumpUntil(() => page.Genre == "Hip-Hop");
        Assert.Equal("Hip-Hop", page.DisplayName);
        Assert.True(page.CanUndoGenreRule);
        Assert.Equal(Noctis.Localization.Loc.T("Genres.UndoRule", "Rap → Hip-Hop"), page.UndoGenreRuleText);
        Assert.Equal(2, page.SongCount);

        // A play source or link that still says "Rap" opens Hip-Hop.
        using var old = new GenreDetailViewModel("rap", lib, player);
        Assert.Equal("Hip-Hop", old.Genre);
        await PumpUntil(() => old.SongCount == 2);

        // Undo a rename: nothing is left under Hip-Hop, so the page goes back to Rap.
        page.UndoGenreRuleCommand.Execute(null);
        await PumpUntil(() => page.Genre == "Rap");
        Assert.Equal(2, page.SongCount);

        // The page left open in history follows on the next library update, spelled as the
        // songs (and the Genres page) spell it, not as the old link did (12-18).
        lib.RaiseLibraryUpdated();
        await PumpUntil(() => old.Genre == "Rap");
        Assert.Equal("Rap", old.Genre);
    }

    [AvaloniaFact]
    public async Task GenresList_RenameUpdatesInPlace_AndKeepsTheScrollPosition()
    {
        GenresScrollCostTests.EnsureAppStyles();
        Directory.CreateDirectory(_root);
        var lib = Library(Enumerable.Range(0, 120).Select(i => ($"Genre {i:000}", 1 + i % 3)).ToArray());
        var settings = CreateSettings(lib);
        await settings.LoadAsync();
        var player = Player(lib);
        using var vm = new GenresViewModel(lib, player) { ViewMode = "list" };
        vm.RuleActions = new GenreRuleActions(settings, lib, player)
        {
            ShowDialog = d => { d.NewName = "Genre 060 renamed"; d.ConfirmCommand.Execute(null); return Task.CompletedTask; },
        };
        var view = new GenresView { DataContext = vm };
        var window = new Window { Width = 1200, Height = 700, Content = view };
        window.Show();
        vm.IsActive = true;
        await PumpUntil(() => vm.Rows.Count == 120);

        var list = view.FindControl<ListBox>("GenreList")!;
        var scroller = list.GetVisualDescendants().OfType<ScrollViewer>().First();
        scroller.Offset = new Vector(0, 38 * 55);
        await PumpUntil(() => false, 150);
        var offset = scroller.Offset.Y;
        Assert.True(offset > 1000, $"offset {offset}");
        var keep = vm.Rows.First(r => r.Name == "Genre 059");
        var resets = 0;
        vm.Rows.CollectionChanged += (_, e) => { if (e.Action == NotifyCollectionChangedAction.Reset) resets++; };

        // The right-click menu: Play, Shuffle, Rename, Merge Into (no dots, owner 12-18); no Undo yet.
        var row = vm.Rows.First(r => r.Name == "Genre 060");
        view.OpenGenreMenu(list, row, vm);
        Assert.True(view.GenreMenu!.IsOpen);
        var items = view.GenreMenu.Items.OfType<MenuItem>().Where(i => i.IsVisible).Select(i => i.Header as string).ToList();
        Assert.Equal(new[] { "LibraryAlbums.Play", "LibraryAlbums.Shuffle", "Genres.Rename", "Genres.MergeInto" }.Select(k => Noctis.Localization.Loc.T(k)), items);
        Assert.All(items, h => Assert.False(h!.EndsWith("…") || h.EndsWith("..."), h));
        view.GenreMenu.Close();

        await vm.RenameGenreCommand.ExecuteAsync(row);
        lib.RaiseLibraryUpdated();
        await PumpUntil(() => vm.Rows.Any(r => r.Name == "Genre 060 renamed"));
        await PumpUntil(() => false, 150);

        Assert.DoesNotContain(vm.Rows, r => r.Name == "Genre 060");
        Assert.Same(keep, vm.Rows.First(r => r.Name == "Genre 059")); // untouched rows stay the same objects
        Assert.Equal(0, resets);
        Assert.Equal(offset, scroller.Offset.Y, 1);

        // Now the renamed genre's menu offers Undo.
        view.OpenGenreMenu(list, vm.Rows.First(r => r.Name == "Genre 060 renamed"), vm);
        var undo = view.GenreMenu!.Items.OfType<MenuItem>().Last();
        Assert.True(undo.IsVisible);
        Assert.Equal(Noctis.Localization.Loc.T("Genres.UndoRule", "Genre 060 → Genre 060 renamed"), undo.Header);
        view.GenreMenu.Close();
        window.Close();
    }

    [AvaloniaFact]
    public void Dialog_View_RenameTurnsIntoMerge_AndMergeIntoPicksFromTheList()
    {
        AddToPlaylistDialogTests.EnsureAppStyles();
        var others = new[] { new GenreChoiceRow("Hip-Hop", 3), new GenreChoiceRow("Rock", 1) };
        var vm = new GenreRuleDialogViewModel(GenreRuleDialogMode.Rename, "Hip Hop", others);
        var win = new GenreRuleDialog(vm) { Width = 1100, Height = 820 };
        win.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var confirm = win.FindControl<Button>("ConfirmButton")!;
            Assert.True(win.FindControl<TextBox>("NameBox")!.IsEffectivelyVisible);
            Assert.False(win.FindControl<TextBox>("SearchBox")!.IsEffectivelyVisible);
            Assert.False(confirm.IsEffectivelyEnabled);
            vm.NewName = "Hip-Hop";
            Dispatcher.UIThread.RunJobs();
            Assert.True(confirm.IsEffectivelyEnabled);
            Assert.Equal(Noctis.Localization.Loc.T("Genres.MergeButton"), Avalonia.Automation.AutomationProperties.GetName(confirm));
            Assert.Equal(vm.ConfirmText, win.FindControl<TextBlock>("ConfirmLine")!.Text);
            confirm.Command!.Execute(null);
            Assert.Equal("Hip-Hop", vm.Result);
        }
        finally { win.Close(); }

        var merge = new GenreRuleDialogViewModel(GenreRuleDialogMode.Merge, "Hip Hop", others);
        var win2 = new GenreRuleDialog(merge) { Width = 1100, Height = 820 };
        win2.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            Assert.True(win2.FindControl<TextBox>("SearchBox")!.IsEffectivelyVisible);
            var rows = win2.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("grd-row")).ToList();
            Assert.Equal(2, rows.Count);
            rows[1].Command!.Execute(rows[1].CommandParameter);
            Dispatcher.UIThread.RunJobs();
            Assert.True(win2.FindControl<Button>("ConfirmButton")!.IsEffectivelyEnabled);
            merge.ConfirmCommand.Execute(null);
            Assert.Equal(("Rock", true), (merge.Result, merge.ResultIsMerge));
        }
        finally { win2.Close(); }
    }

    // ── Files are never written ──

    [AvaloniaFact]
    public async Task RenameAndMerge_NeverWriteATag()
    {
        Directory.CreateDirectory(_root);
        var dir = Path.Combine(_root, "file");
        Directory.CreateDirectory(dir);
        var path = ReplayGainWriteTests.CreateFlac(dir);
        using (var f = TagLib.File.Create(path))
        {
            f.Tag.Title = "Song";
            f.Tag.Album = "Album";
            ((TagLib.Ogg.XiphComment)f.GetTag(TagLib.TagTypes.Xiph, true)).SetField("GENRE", new[] { "Hip Hop" });
            f.Save();
        }
        var before = await File.ReadAllBytesAsync(path);
        var stamp = File.GetLastWriteTimeUtc(path);
        var track = new MetadataService().ReadTrackMetadata(path)!;
        Assert.Equal("Hip Hop", track.Genre);

        var lib = new FakeLibraryService();
        var album = new Album { Id = track.AlbumId, Name = "Album", Artist = "A", Tracks = new() { track } };
        lib.TrackList.Add(track);
        lib.Albums = new List<Album> { album };
        var settings = CreateSettings(lib);
        await settings.LoadAsync();
        var actions = new GenreRuleActions(settings, lib, null)
        {
            ShowDialog = vm => { vm.NewName = "Hip-Hop"; vm.ConfirmCommand.Execute(null); return Task.CompletedTask; },
        };
        await actions.RenameAsync("Hip Hop");
        settings.MergeGenreSpellings = true;
        await settings.SaveAsync();
        Assert.Equal("Hip-Hop", track.GenreDisplay);

        Assert.Equal("Hip Hop", track.Genre);
        Assert.Equal(0, lib.SaveCount);
        Assert.Equal(before, await File.ReadAllBytesAsync(path));
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(path));
        Assert.Equal("Hip Hop", new MetadataService().ReadTrackMetadata(path)!.Genre);
    }

    // ── Speed ──

    [Fact]
    public void LargeLibrary_ReadingGenresWithRules_StaysFast()
    {
        const int count = 100_000;
        var rnd = new Random(3);
        var spellings = new[] { "{0}", "{0} Music", "{0}-Core", "{0} core", "{0}core" };
        var tracks = new List<Track>(count);
        for (var i = 0; i < count; i++)
        {
            var g = rnd.Next(2000);
            var a = string.Format(spellings[rnd.Next(spellings.Length)], $"Genre{g}");
            tracks.Add(new Track { Genre = i % 3 == 0 ? $"{a}; Genre{rnd.Next(2000)}, Rock" : a });
        }
        var seeds = new[] { "Genre7", "Rock" };

        double Pass()
        {
            var sw = Stopwatch.StartNew();
            var n = 0;
            foreach (var t in tracks)
            {
                n += Track.SplitGenres(t.Genre).Length;
                if (Track.SharesGenre(seeds, t.Genre)) n++;
                if (GenresViewModel.TrackHasGenre(t, "Genre12")) n++;
            }
            Assert.True(n > 0);
            return sw.Elapsed.TotalMilliseconds;
        }

        Pass(); // warm-up
        var plain = Enumerable.Range(0, 3).Min(_ => Pass());

        var rules = Enumerable.Range(0, 300).Select(i => new GenreAlias($"Genre{i} Music", $"Genre{i + 1}")).ToList();
        GenreRules.Configure(rules, mergeSpellings: true);
        var spell = Stopwatch.StartNew();
        GenreRules.UpdateSpellings(tracks);
        spell.Stop();
        Pass();
        var withRules = Enumerable.Range(0, 3).Min(_ => Pass());
        _o.WriteLine($"100k songs, split + shares + has-genre: {plain:F0} ms without rules, {withRules:F0} ms with 300 rules + one spelling; picking spellings {spell.Elapsed.TotalMilliseconds:F0} ms");

        Assert.True(withRules < Math.Max(plain * 4, 400), $"{withRules:F0} ms with rules vs {plain:F0} ms without");
        Assert.True(spell.Elapsed.TotalMilliseconds < 1500, $"spellings {spell.Elapsed.TotalMilliseconds:F0} ms");
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

[CollectionDefinition("UI language switch", DisableParallelization = true)]
public class UiLanguageSwitchCollection { }

/// <summary>
/// 11-30 (lead review): the playlist header's "Created July 2026 · Updated Jul 18" and the
/// album-run header's "· 12 TRACKS" were English in every language; and the album header's
/// "12 tracks" is checked through the app's own start-up step (the shell passes the localized
/// count to Core). These switch the app's language, so nothing else runs beside them.
/// </summary>
[Collection("UI language switch")]
public class PlaylistHeaderLanguageTests
{
    private static void EnsureAppStyles()
    {
        var app = Application.Current!;
        if (app.Resources.TryGetResource("HeartFillIcon", null, out _)) return;
        app.Resources["InterSemiBold"] = FontFamily.Default;
        app.Resources.MergedDictionaries.Add(new ResourceInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Icons.axaml") });
        app.Styles.Add(new StyleInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Styles.axaml") });
    }

    private static (PlaylistViewModel Vm, FakeLibraryService Lib, PlayerViewModel Player, TestPersistenceService Persistence, SidebarViewModel Sidebar) Playlist()
    {
        var lib = new FakeLibraryService();
        var tracks = Enumerable.Range(0, 12).Select(i => new Track
        {
            Title = $"Movement {i + 1}", Artist = "Orchestre de Paris", Album = "Long Works", Duration = TimeSpan.FromMinutes(4),
        }).ToList();
        lib.TrackList.AddRange(tracks);
        var persistence = new TestPersistenceService();
        var player = new PlayerViewModel(new FakeAudioPlayer(), lib, persistence, new FakeAnimatedCoverService());
        var sidebar = new SidebarViewModel(persistence, lib);
        var playlist = new Playlist
        {
            Name = "Night Drive", TrackIds = tracks.Select(t => t.Id).ToList(),
            CreatedAt = new DateTime(2025, 7, 14, 12, 0, 0, DateTimeKind.Utc),
            ModifiedAt = new DateTime(DateTime.Now.Year, 3, 18, 12, 0, 0, DateTimeKind.Utc),
        };
        sidebar.Playlists.Add(playlist);
        return (new PlaylistViewModel(playlist, player, lib, persistence, sidebar), lib, player, persistence, sidebar);
    }

    private static async Task Loaded(PlaylistViewModel vm)
    {
        var deadline = Environment.TickCount64 + 5000;
        while (vm.TrackCount != 12 && Environment.TickCount64 < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(5);
        }
        Assert.Equal(12, vm.TrackCount);
    }

    [AvaloniaTheory]
    [InlineData("de", "Erstellt ", "Aktualisiert ", "12 Titel", "·  12 TITEL")]
    [InlineData("ru", "Создан ", "Обновлён ", "12 треков", "·  12 ТРЕКОВ")]
    public async Task PlaylistHeader_ReadsInTheAppLanguage_AndFollowsASwitch(string culture, string created, string updated, string count, string runCount)
    {
        EnsureAppStyles();
        var (vm, _, _, _, _) = Playlist();
        await Loaded(vm);
        var view = new PlaylistView { DataContext = vm };
        var window = new Window { Width = 1100, Height = 800, Content = view };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            Assert.StartsWith("Created ", vm.CreatedDateDisplay); // English first

            var raised = new List<string?>();
            vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
            Loc.Instance.SetCulture(culture); // a live switch with the page up
            for (var i = 0; i < 5; i++) { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); }

            var ui = Loc.Instance.Culture;
            Assert.Contains(nameof(PlaylistViewModel.CreatedDateDisplay), raised);
            Assert.Contains(nameof(PlaylistViewModel.ModifiedDateDisplay), raised);
            Assert.Contains(nameof(PlaylistViewModel.TrackCountText), raised);
            Assert.Equal(created + new DateTime(2025, 7, 14).ToString(ui.DateTimeFormat.YearMonthPattern, ui), vm.CreatedDateDisplay);
            Assert.StartsWith(updated, vm.ModifiedDateDisplay);
            Assert.Contains("18", vm.ModifiedDateDisplay);
            Assert.DoesNotContain("Mar", vm.ModifiedDateDisplay);
            Assert.Equal(count, vm.TrackCountText);

            var runHeader = view.GetVisualDescendants().OfType<TextBlock>()
                .First(t => t.Classes.Contains("run-count") && t.IsEffectivelyVisible);
            Assert.Equal(runCount, runHeader.Text);
        }
        finally
        {
            Loc.Instance.SetCulture("en");
            window.Close();
        }
    }

    /// <summary>The album header's "12 tracks" through the app's start-up step: the shell hands
    /// Core its localized track count (Album.SetDisplayTextFormats), not a test stub.</summary>
    [AvaloniaFact]
    public void AlbumHeader_TrackCount_IsTranslated_AfterTheAppsStartUp()
    {
        var services = new ServiceCollection();
        var program = typeof(App).Assembly.GetType("Noctis.Program")!;
        program.GetMethod("ConfigureServices", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [services]);
        services.AddSingleton<IAudioPlayer>(new FakeAudioPlayer());
        var provider = services.BuildServiceProvider();
        App.Services = provider;
        try
        {
            _ = provider.GetRequiredService<MainWindowViewModel>(); // the start-up wiring
            var album = new Album { TrackCount = 12 };
            Assert.Equal("12 tracks", album.TrackCountText);

            Loc.Instance.SetCulture("de");
            Assert.Equal("12 Titel", album.TrackCountText);
            Loc.Instance.SetCulture("ru");
            Assert.Equal("12 треков", album.TrackCountText);
            Assert.Equal("1 трек", new Album { TrackCount = 1 }.TrackCountText);
        }
        finally
        {
            Loc.Instance.SetCulture("en");
            (App.Services as IDisposable)?.Dispose();
            App.Services = null;
        }
    }
}

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Resources;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Noctis.Localization;
using Noctis.Models;
using Noctis.ViewModels;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 11-30 (lead review): album headers ("1h 10m", "55m 51s"), playlist totals, the artist page's
/// Total length tile and the Artists/Genres lists' Time column spelled English units in every
/// language. Each language's strings are read straight from the resources; the album formats
/// are static, so this runs in the album-caption collection (no parallel album tests).
/// </summary>
[Collection("Album card song count")]
public class LocalizedDurationsTests
{
    private static readonly ResourceManager Strings = new("Noctis.Localization.Strings", typeof(Loc).Assembly);

    private static Func<string, object[], string> In(string culture)
    {
        var c = CultureInfo.GetCultureInfo(culture);
        return (key, args) => string.Format(c, Strings.GetString(key, c)!, args);
    }

    [Theory]
    [InlineData("en", "1h 10m", "42 min", "55m 51s")]
    [InlineData("de", "1 Std. 10 Min.", "42 Min.", "55 Min. 51 s")]
    [InlineData("ru", "1 ч 10 мин", "42 мин", "55 мин 51 с")]
    [InlineData("fr", "1 h 10 min", "42 min", "55 min 51 s")]
    [InlineData("ja", "1時間10分", "42分", "55分51秒")]
    [InlineData("tr", "1 sa 10 dk", "42 dk", "55 dk 51 sn")]
    [InlineData("ar", "1 س 10 د", "42 د", "55 د 51 ث")]
    [InlineData("fa", "1 ساعت 10 دقیقه", "42 دقیقه", "55 دقیقه 51 ثانیه")]
    [InlineData("nl", "1 u 10 min", "42 min", "55 min 51 s")]
    [InlineData("ko", "1시간 10분", "42분", "55분 51초")]
    [InlineData("es", "1 h 10 min", "42 min", "55 min 51 s")]
    [InlineData("zh-Hans", "1 小时 10 分钟", "42 分钟", "55 分 51 秒")]
    [InlineData("zh-Hant", "1 小時 10 分鐘", "42 分鐘", "55 分 51 秒")]
    public void AlbumHeader_LengthsReadInTheAppLanguage(string culture, string hours, string minutes, string minutesSeconds)
    {
        try
        {
            Album.SetDurationText(In(culture));
            Assert.Equal(hours, new Album { TotalDuration = TimeSpan.FromMinutes(70) }.TotalDurationFormatted);
            Assert.Equal(minutes, new Album { TotalDuration = TimeSpan.FromMinutes(42) }.TotalDurationFormatted);
            Assert.Equal(minutesSeconds, new Album { TotalDuration = new TimeSpan(0, 55, 51) }.HeaderDurationFormatted);
            Assert.Equal(hours, Album.FormatHeaderDuration(TimeSpan.FromMinutes(70))); // Artists / Genres Time column
        }
        finally { Album.SetDurationText(null); }
    }

    [Fact]
    public void AlbumHeader_KeepsItsShape_InEnglishByDefault()
    {
        Album.SetDurationText(null);
        Assert.Equal("3m 47s", new Album { TotalDuration = new TimeSpan(0, 3, 47) }.HeaderDurationFormatted);
        Assert.Equal("1h 20m", new Album { TotalDuration = TimeSpan.FromMinutes(80) }.HeaderDurationFormatted);
        Assert.Equal("1 min", new Album { TotalDuration = TimeSpan.FromSeconds(40) }.TotalDurationFormatted);
    }

    /// <summary>A language switch re-raises the album lengths with the other captions.</summary>
    [Fact]
    public void LanguageSwitch_ReRaisesTheAlbumLengths()
    {
        var album = new Album { TotalDuration = TimeSpan.FromMinutes(70) };
        var raised = new List<string?>();
        album.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        album.NotifyCaptionChanged();
        Assert.Contains(nameof(Album.TotalDurationFormatted), raised);
        Assert.Contains(nameof(Album.HeaderDurationFormatted), raised);
    }

    [Theory]
    [InlineData("en", "52h 10m", "42 min")]
    [InlineData("de", "52 Std. 10 Min.", "42 Min.")]
    [InlineData("ru", "52 ч 10 мин", "42 мин")]
    [InlineData("nl", "52 u 10 min", "42 min")]
    public void PlaylistAndArtistTotals_ReadInTheAppLanguage(string culture, string hours, string minutes)
    {
        Assert.Equal(hours, DurationText.HoursMinutes(TimeSpan.FromMinutes(52 * 60 + 10.9), In(culture)));
        Assert.Equal(minutes, DurationText.HoursMinutes(TimeSpan.FromMinutes(42.9), In(culture)));
    }

    /// <summary>The PC link's "Too many failed sign-ins. Try again in 5 min." came from the
    /// server client in English, wrapped in a translated "Couldn't connect" line.</summary>
    [Fact]
    public void ComputerLink_LockedOut_IsTheTranslatedSentence()
    {
        var text = SettingsViewModel.ComputerLinkErrorText(new Noctis.Mobile.Services.Account.NoctisServerException(
            Noctis.Mobile.Services.Account.NoctisErrorKind.LockedOut, "Too many failed sign-ins. Try again in 5 min."));
        Assert.Equal(Loc.T("Mobile.Account.Error.LockedOut"), text);
        Assert.DoesNotContain("5 min", text);
    }

    [AvaloniaFact]
    public async Task PlaylistHeader_UsesTheSharedFormat_AndReReadsIt()
    {
        var lib = new FakeLibraryService();
        var persistence = new TestPersistenceService();
        var player = new PlayerViewModel(new FakeAudioPlayer(), lib, persistence, new FakeAnimatedCoverService());
        var a = new Track { Title = "A", Artist = "X", Duration = TimeSpan.FromMinutes(40) };
        var b = new Track { Title = "B", Artist = "X", Duration = TimeSpan.FromMinutes(40) };
        lib.TrackList.AddRange(new[] { a, b });
        var playlist = new Playlist { Name = "Mix", TrackIds = new List<Guid> { a.Id, b.Id } };
        var sidebar = new SidebarViewModel(persistence, lib);
        sidebar.Playlists.Add(playlist);
        var vm = new PlaylistViewModel(playlist, player, lib, persistence, sidebar);
        var deadline = Environment.TickCount64 + 5000;
        while (vm.TotalDuration != "1 hr 20 min" && Environment.TickCount64 < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(5);
        }
        // 12-13: the sidebar's long form, one form for a playlist's length everywhere.
        Assert.Equal(DurationText.PlaylistLength(TimeSpan.FromMinutes(80)), vm.TotalDuration);
        Assert.Equal("1 hr 20 min", vm.TotalDuration);

        vm.TotalDuration = "stale";
        vm.RefreshLocalizedTexts(); // what the view calls on a language switch
        Assert.Equal("1 hr 20 min", vm.TotalDuration);
    }

    /// <summary>12-13: a playlist's length read "3h 7m" on its page and "3 hr 7 min" in the
    /// sidebar; one form now, in the app language.</summary>
    [Theory]
    [InlineData("en", "3 hr 7 min", "42 min")]
    [InlineData("de", "3 Std. 7 Min.", "42 Min.")]
    [InlineData("ru", "3 ч 7 мин", "42 мин")]
    [InlineData("nl", "3 u 7 min", "42 min")]
    public void PlaylistLength_IsTheLongForm_InTheAppLanguage(string culture, string hours, string minutes)
    {
        Assert.Equal(hours, DurationText.PlaylistLength(TimeSpan.FromMinutes(3 * 60 + 7.9), In(culture)));
        Assert.Equal(minutes, DurationText.PlaylistLength(TimeSpan.FromMinutes(42.9), In(culture)));
    }

    [AvaloniaFact]
    public async Task ArtistTotalLength_UsesTheSharedFormat_AndReReadsIt()
    {
        var lib = new FakeLibraryService();
        var persistence = new TestPersistenceService();
        var player = new PlayerViewModel(new FakeAudioPlayer(), lib, persistence, new FakeAnimatedCoverService());
        var albumId = Guid.NewGuid();
        var songs = Enumerable.Range(0, 3).Select(i => new Track
        {
            Title = $"S{i}", Artist = "Prince", AlbumArtist = "Prince", Album = "Purple", AlbumId = albumId, Duration = TimeSpan.FromMinutes(14),
        }).ToList();
        lib.TrackList.AddRange(songs);
        ((List<Album>)lib.Albums).Add(new Album { Id = albumId, Name = "Purple", Artist = "Prince", TrackCount = 3, Tracks = songs });
        var vm = new ArtistDetailViewModel("Prince", lib, player);
        var deadline = Environment.TickCount64 + 5000;
        while (vm.TotalLengthDisplay != "42 min" && Environment.TickCount64 < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(5);
        }
        // 42 minutes: "42 min" like the album and playlist headers (it read "42m").
        Assert.Equal("42 min", vm.TotalLengthDisplay);

        vm.TotalLengthDisplay = "stale";
        vm.RefreshLocalizedTexts();
        Assert.Equal("42 min", vm.TotalLengthDisplay);
    }
}

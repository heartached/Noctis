using System;
using System.Globalization;
using System.Resources;
using Noctis.Localization;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 11-30 (lead review): the Statistics durations ("1d 4h 31m") had English unit letters in every
/// language. They now come from DurationText in the UI language's short units. Each language's
/// strings are read straight from the resources, so the app's language (which other tests
/// switch in parallel) is never touched.
/// </summary>
public class DurationTextTests
{
    private static readonly ResourceManager Strings = new("Noctis.Localization.Strings", typeof(Loc).Assembly);
    private static readonly TimeSpan Days = TimeSpan.FromDays(7) + TimeSpan.FromHours(12) + TimeSpan.FromMinutes(6);
    private static readonly TimeSpan Hours = TimeSpan.FromHours(3) + TimeSpan.FromMinutes(5);
    private static readonly TimeSpan Minutes = TimeSpan.FromMinutes(42);

    private static Func<string, object[], string> In(string culture)
    {
        var c = CultureInfo.GetCultureInfo(culture);
        return (key, args) => string.Format(c, Strings.GetString(key, c)!, args);
    }

    [Theory]
    [InlineData("en", "7d 12h 6m", "3h 5m", "42 min")]
    [InlineData("de", "7 T. 12 Std. 6 Min.", "3 Std. 5 Min.", "42 Min.")]
    [InlineData("es", "7 d 12 h 6 min", "3 h 5 min", "42 min")]
    [InlineData("fr", "7 j 12 h 6 min", "3 h 5 min", "42 min")]
    [InlineData("ru", "7 д 12 ч 6 мин", "3 ч 5 мин", "42 мин")]
    [InlineData("tr", "7 g 12 sa 6 dk", "3 sa 5 dk", "42 dk")]
    [InlineData("ar", "7 ي 12 س 6 د", "3 س 5 د", "42 د")]
    [InlineData("fa", "7 روز 12 ساعت 6 دقیقه", "3 ساعت 5 دقیقه", "42 دقیقه")]
    [InlineData("nl", "7 d 12 u 6 min", "3 u 5 min", "42 min")]
    [InlineData("ja", "7日12時間6分", "3時間5分", "42分")]
    [InlineData("ko", "7일 12시간 6분", "3시간 5분", "42분")]
    [InlineData("zh-Hans", "7 天 12 小时 6 分钟", "3 小时 5 分钟", "42 分钟")]
    [InlineData("zh-Hant", "7 天 12 小時 6 分鐘", "3 小時 5 分鐘", "42 分鐘")]
    public void Units_AreTheLanguages(string culture, string days, string hours, string minutes)
    {
        var text = In(culture);
        Assert.Equal(days, DurationText.Short(Days, text));
        Assert.Equal(hours, DurationText.Short(Hours, text));
        Assert.Equal(minutes, DurationText.Short(Minutes, text));
    }

    [Fact]
    public void RoundsToTheMinute_AndNeverGoesNegative()
    {
        var text = In("en");
        Assert.Equal("1d 0h 0m", DurationText.Short(TimeSpan.FromMinutes(1439.6), text));
        Assert.Equal("1h 0m", DurationText.Short(TimeSpan.FromMinutes(59.5), text));
        Assert.Equal("0 min", DurationText.Short(TimeSpan.FromSeconds(-5), text));
    }
}

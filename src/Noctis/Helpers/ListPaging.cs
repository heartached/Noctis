using System;
using Noctis.Localization;

namespace Noctis.Helpers;

/// <summary>
/// Pages of a long song list (owner 12-17: "like 50 per tab"): the artist page's Songs tab and the
/// playlist page. Pages count from 0; the range reads "51–100 of 228" in the UI language
/// (ArtistDetail.SongsPageRange), numbers in the culture's digits.
/// </summary>
public static class ListPaging
{
    /// <summary>Songs on one page.</summary>
    public const int PageSize = 50;

    /// <summary>Pages for <paramref name="total"/> songs (one at least, empty or not).</summary>
    public static int PageCount(int total, int size = PageSize) => Math.Max(1, (total + size - 1) / size);

    /// <summary><paramref name="page"/> kept between the first page and the last one there is.</summary>
    public static int Clamp(int page, int total, int size = PageSize) => Math.Clamp(page, 0, PageCount(total, size) - 1);

    /// <summary>The pager shows only when there is more than one page.</summary>
    public static bool HasPages(int total, int size = PageSize) => total > size;

    /// <summary>"51–100 of 228"; empty for an empty list.</summary>
    public static string RangeText(int page, int total, int size = PageSize) => total == 0
        ? string.Empty
        : Loc.T("ArtistDetail.SongsPageRange",
            (page * size + 1).ToString("N0", Loc.Instance.Culture),
            Math.Min(total, (page + 1) * size).ToString("N0", Loc.Instance.Culture),
            total.ToString("N0", Loc.Instance.Culture));
}

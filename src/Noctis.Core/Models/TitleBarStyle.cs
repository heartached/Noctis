using System;

namespace Noctis.Models;

/// <summary>
/// The main window's title bar (Discord 12-15, DendyAly: "make this top bar merge with the window
/// itself ... with mac os type style of buttons"; Halil: "let the choice for mac os or windows or
/// default bar"). The window applies it per platform (WindowTitleBar in Noctis.Helpers).
/// </summary>
public enum TitleBarStyle
{
    /// <summary>The system's own title bar above the window: what every existing install shows.</summary>
    Default,
    /// <summary>No separate bar: the page runs to the top edge, with minimize, maximize and close
    /// at the top right as Windows draws them.</summary>
    Windows,
    /// <summary>No separate bar: the page runs to the top edge, with three round red, yellow and
    /// green buttons at the top left as macOS draws them.</summary>
    Mac,
}

public static class TitleBarStyleSettings
{
    /// <summary>Setting value for the system title bar, today's look.</summary>
    public const string DefaultSetting = nameof(TitleBarStyle.Default);

    /// <summary>Parses the persisted setting by NAME; anything unknown (a bare number too) is the
    /// system title bar, so a damaged value never takes the window's buttons away.</summary>
    public static TitleBarStyle Parse(string? setting)
    {
        var name = setting?.Trim();
        if (string.IsNullOrEmpty(name) || !char.IsLetter(name[0])) return TitleBarStyle.Default;
        return Enum.TryParse<TitleBarStyle>(name, ignoreCase: true, out var style) && Enum.IsDefined(style)
            ? style
            : TitleBarStyle.Default;
    }
}

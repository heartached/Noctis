using System;

namespace Noctis.Models;

/// <summary>
/// Where the mini player sits among the other windows (GitHub #272: "fix the mini player on
/// the desktop"). The window applies it per platform (MiniPlayerLayers in Noctis.Helpers).
/// </summary>
public enum MiniPlayerLayer
{
    /// <summary>Above every other window: what every existing install shows.</summary>
    OnTop,
    /// <summary>An ordinary window: other apps cover it, a click brings it forward.</summary>
    Normal,
    /// <summary>A desktop widget: behind every app window, never raised by a click.</summary>
    Desktop,
}

public static class MiniPlayerLayerSettings
{
    /// <summary>Setting value for always-on-top, today's behaviour.</summary>
    public const string DefaultSetting = nameof(MiniPlayerLayer.OnTop);

    /// <summary>Parses the persisted setting by NAME; anything unknown (a bare number too) is
    /// always-on-top, so a damaged value never hides the mini player behind other windows.</summary>
    public static MiniPlayerLayer Parse(string? setting)
    {
        var name = setting?.Trim();
        if (string.IsNullOrEmpty(name) || !char.IsLetter(name[0])) return MiniPlayerLayer.OnTop;
        return Enum.TryParse<MiniPlayerLayer>(name, ignoreCase: true, out var layer) && Enum.IsDefined(layer)
            ? layer
            : MiniPlayerLayer.OnTop;
    }
}

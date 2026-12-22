using System;
using System.Globalization;
using Avalonia;
using Avalonia.Data.Converters;
using Avalonia.Media;

namespace Noctis.Helpers;

/// <summary>
/// Resolves a StreamGeometry resource key ("SettingsIcon") from Assets/Icons.axaml to the
/// geometry itself, so a data template can draw an icon named by its view model
/// (the Settings rail). Unknown keys yield null and the PathIcon draws nothing.
/// </summary>
public sealed class IconKeyConverter : IValueConverter
{
    public static readonly IconKeyConverter Instance = new();

    /// <summary>The sidebar's bitmap icons (PNG opacity masks), for rail keys that are not geometries.</summary>
    public static readonly Noctis.Converters.IconKeyToGeometryConverter Bitmap = new();

    /// <summary>True when the key is one of the bitmap sidebar icons rather than a geometry.</summary>
    public static readonly FuncValueConverter<string?, bool> IsBitmap = new(Noctis.Converters.IconKeyToGeometryConverter.HasKey);

    /// <summary>The inverse: the key names a StreamGeometry drawn with a PathIcon (sidebar + rail).</summary>
    public static readonly FuncValueConverter<string?, bool> IsGeometry = new(k => !Noctis.Converters.IconKeyToGeometryConverter.HasKey(k));

    /// <summary>
    /// The two-tone drawing of an icon key, when Icons.axaml has one: the ControlTemplate named
    /// like the key with "Glyph" for "Icon" (CoverFlowIcon, CoverFlowGlyph). The View menu's
    /// tiles show it in place of the one-colour PathIcon.
    /// </summary>
    public static Avalonia.Controls.Templates.IControlTemplate? TileGlyphFor(string? key)
    {
        if (key is null || !key.EndsWith("Icon", StringComparison.Ordinal)) return null;
        var glyphKey = string.Concat(key.AsSpan(0, key.Length - 4), "Glyph");
        return Application.Current?.TryGetResource(glyphKey, null, out var res) == true
            ? res as Avalonia.Controls.Templates.IControlTemplate
            : null;
    }

    /// <summary>The key's two-tone drawing, or null.</summary>
    public static readonly FuncValueConverter<string?, Avalonia.Controls.Templates.IControlTemplate?> TileGlyph = new(TileGlyphFor);

    /// <summary>True when the key has a two-tone drawing.</summary>
    public static readonly FuncValueConverter<string?, bool> HasTileGlyph = new(k => TileGlyphFor(k) != null);

    /// <summary>A geometry key without a two-tone drawing: the tile draws its PathIcon.</summary>
    public static readonly FuncValueConverter<string?, bool> IsPlainGeometry =
        new(k => !Noctis.Converters.IconKeyToGeometryConverter.HasKey(k) && TileGlyphFor(k) == null);

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not string key || key.Length == 0) return null;
        return Application.Current?.TryGetResource(key, null, out var res) == true ? res as Geometry : null;
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

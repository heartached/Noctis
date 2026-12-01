using System.Globalization;
using System.Reflection;
using System.Text;
using Avalonia;
using Avalonia.Styling;
using Avalonia.VisualTree;

namespace Noctis.Services;

/// <summary>
/// Diagnostic for the memory probe (<see cref="MemoryProbeDriver"/>, command <c>styles</c>): counts
/// the style instances every control in the window carries, by style, and how many of them are
/// active. A style whose selector names a class gets an instance (and class activators) on every
/// control of its type in its scope whether the class is ever set or not; these are most of a
/// built page's managed bytes. Reads Avalonia internals by reflection: diagnostics only.
/// </summary>
internal static class StyleInstanceCensus
{
    public static string Write(Visual root, string path)
    {
        var getStore = typeof(AvaloniaObject).GetMethod("GetValueStore", BindingFlags.Instance | BindingFlags.NonPublic);
        if (getStore is null) return "no GetValueStore";
        PropertyInfo? framesProp = null, sourceProp = null;
        FieldInfo? activeField = null;
        var byStyle = new Dictionary<object, (int Count, int Active)>(ReferenceEqualityComparer.Instance);
        int controls = 0, instances = 0, active = 0;
        foreach (var visual in root.GetVisualDescendants().Prepend(root))
        {
            controls++;
            var store = getStore.Invoke(visual, null);
            if (store is null) continue;
            framesProp ??= store.GetType().GetProperty("Frames", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            if (framesProp?.GetValue(store) is not System.Collections.IEnumerable frames) continue;
            foreach (var frame in frames)
            {
                if (frame.GetType().Name != "StyleInstance") continue;
                sourceProp ??= frame.GetType().GetProperty("Source");
                activeField ??= frame.GetType().GetField("_isActive", BindingFlags.Instance | BindingFlags.NonPublic);
                var style = sourceProp?.GetValue(frame) ?? "?";
                var isActive = activeField?.GetValue(frame) is true;
                instances++;
                if (isActive) active++;
                var c = byStyle.GetValueOrDefault(style);
                byStyle[style] = (c.Count + 1, c.Active + (isActive ? 1 : 0));
            }
        }
        var sb = new StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture, $"controls={controls} styleInstances={instances} active={active} styles={byStyle.Count}");
        foreach (var (style, (count, act)) in byStyle.OrderByDescending(kv => kv.Value.Count))
        {
            var selector = style is Style s ? s.Selector?.ToString() ?? "(no selector)" : style.ToString();
            sb.AppendLine(CultureInfo.InvariantCulture, $"{count}\t{act}\t{selector}");
        }
        File.WriteAllText(path, sb.ToString());
        return $"controls={controls} styleInstances={instances} active={active} styles={byStyle.Count}";
    }
}

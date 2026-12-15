using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Data;
using Avalonia.Diagnostics;
using Avalonia.VisualTree;

namespace Noctis.Services;

/// <summary>
/// Diagnostic for the memory probe (<see cref="MemoryProbeDriver"/>, command <c>propdump</c>): every
/// control under the window, by its place in the tree, with every property value that styles or
/// templates set. Two dumps taken before and after a change to style declarations must be equal
/// line for line when the change is meant to keep every control looking the same.
/// </summary>
internal static class StyledValueDump
{
    public static string Write(Visual root, string path)
    {
        var sb = new StringBuilder();
        var lines = 0;
        Walk(root, root.GetType().Name);
        File.WriteAllText(path, sb.ToString());
        return $"lines={lines}";

        void Walk(Visual visual, string at)
        {
            if (visual is AvaloniaObject obj)
            {
                foreach (var property in AvaloniaPropertyRegistry.Instance.GetRegistered(obj)
                             .Concat(AvaloniaPropertyRegistry.Instance.GetRegisteredAttached(obj.GetType()))
                             .Distinct()
                             .OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    AvaloniaPropertyValue diagnostic;
                    try { diagnostic = obj.GetDiagnostic(property); }
                    catch { continue; }
                    if (diagnostic.Priority is not (BindingPriority.Style or BindingPriority.StyleTrigger
                        or BindingPriority.Template or BindingPriority.Animation)) continue;
                    sb.Append(at).Append(' ').Append(property.Name).Append('=')
                      .Append(Convert.ToString(diagnostic.Value, CultureInfo.InvariantCulture)).Append(" @")
                      .Append(diagnostic.Priority).Append('\n');
                    lines++;
                }
            }
            var i = 0;
            foreach (var child in visual.GetVisualChildren())
            {
                var name = child is Avalonia.Controls.Control { Name: { Length: > 0 } n } ? "#" + n : "";
                Walk(child, $"{at}/{i++}:{child.GetType().Name}{name}");
            }
        }
    }
}

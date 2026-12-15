using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.VisualTree;

namespace Noctis.Helpers;

/// <summary>
/// A data template that keeps the cells its word layers let go and hands them out again.
///
/// 12-14 (GitHub #270, RAM climbing with the lyrics page open): word-timed lyrics past
/// <c>LyricsViewModel.WordLayerWindowMinWords</c> keep word cells only on the lines near the sung
/// one, so every line change built one line's cells and dropped another's. A cell lives the ~10 s
/// its line stays in the window: long enough to be promoted past gen0 and gen1, so each dropped
/// line was garbage for a gen2 collection, about a megabyte a line. Here a cell whose word layer
/// lets go of it (its presenter clears it: it loses its parent) goes to a pool, and the next line
/// that builds takes it from there; the presenter gives it the new word as its DataContext and the
/// cell follows it (KaraokeWordText.Word), so nothing in it is bound to the old word.
///
/// Only cells that have left their parent are kept, so a cell still standing in a view that is
/// merely detached (the page navigated away) is never handed out twice. The pool belongs to the
/// template, so it goes with the view that owns it.
/// </summary>
public sealed class RecycledCellTemplate : IDataTemplate
{
    private readonly Stack<Control> _pool = new();

    /// <summary>The template that builds a cell when the pool has none.</summary>
    public IDataTemplate? Template { get; set; }

    /// <summary>Cells kept at most (a few lines' words: the window's line changes and a song change).</summary>
    public int Capacity { get; set; } = 96;

    /// <summary>Tests: cells built by <see cref="Template"/>, and cells handed out again.</summary>
    internal int Built { get; private set; }
    internal int Reused { get; private set; }
    internal int Pooled => _pool.Count;

    public bool Match(object? data) => Template?.Match(data) ?? false;

    public Control? Build(object? param)
    {
        while (_pool.Count > 0)
        {
            var cell = _pool.Pop();
            if (cell.Parent is null && cell.GetVisualParent() is null)
            {
                Reused++;
                return cell;
            }
        }
        var built = Template?.Build(param);
        if (built is null) return null;
        Built++;
        // The cell holds the template (through this handler), never the other way round: a cell
        // the pool does not keep is collected with its layer.
        built.PropertyChanged += OnCellPropertyChanged;
        return built;
    }

    private void OnCellPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != StyledElement.ParentProperty || e.NewValue is not null || sender is not Control cell) return;
        if (_pool.Count < Capacity && !_pool.Contains(cell)) _pool.Push(cell);
    }
}

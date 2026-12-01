using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Logging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Localization;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-01: every playlist page open logged binding errors ("Unable to cast PlaylistViewModel to
/// Track" for the drag card's title, artist, length and cover, which bound the page's view model
/// until a drag gave it a song), noise that hides real binding errors in the session log; and the
/// Added column kept its date in the old language after a language switch with the page open.
/// </summary>
[Collection("UI language switch")]
public class PlaylistPageBindingAndLanguageTests
{
    private sealed class BindingSink : ILogSink, IDisposable
    {
        private readonly ILogSink? _previous = Logger.Sink;
        public List<string> Messages { get; } = new();
        public BindingSink() => Logger.Sink = this;
        public void Dispose() => Logger.Sink = _previous;
        public bool IsEnabled(LogEventLevel level, string area) => level >= LogEventLevel.Warning && area == LogArea.Binding;
        public void Log(LogEventLevel level, string area, object? source, string messageTemplate) => Messages.Add(messageTemplate);
        public void Log(LogEventLevel level, string area, object? source, string messageTemplate, params object?[] propertyValues)
            => Messages.Add(messageTemplate + " " + string.Join(",", propertyValues));
    }

    private static void Pump(int n = 6)
    {
        for (var i = 0; i < n; i++) { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); }
    }

    [AvaloniaFact]
    public async Task OpeningThePage_LogsNoCastErrors()
    {
        using var sink = new BindingSink();
        var (win, _, _, _) = await PlaylistScrollLayoutCycleTests.Mount(PlaylistScrollLayoutCycleTests.AlbumRunTracks(20));
        try
        {
            Pump();
            var casts = sink.Messages.Where(m => m.Contains("cast", StringComparison.OrdinalIgnoreCase)).ToList();
            Assert.True(casts.Count == 0, string.Join("\n", casts));
        }
        finally { win.Close(); }
    }
}

using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using Noctis.Helpers;
using Noctis.Models;
using Noctis.ViewModels;

namespace Noctis.Services.YouTube;

/// <summary>The app's <see cref="MusicVideoSaver"/>: yt-dlp downloads into a temp folder, and the
/// file is kept as the song's own lyrics background video (Settings, on the UI thread), in step.</summary>
internal static class MusicVideoSaving
{
    public static MusicVideoSaver Create(IServiceProvider sp)
    {
        var streams = sp.GetRequiredService<MusicVideoStreamService>();
        var tool = sp.GetRequiredService<YtDlpTool>();
        return new MusicVideoSaver(streams, streams.Store,
            async (videoId, maxHeight, progress, ct) =>
            {
                var runDir = Path.Combine(Path.GetTempPath(), "noctis-mvsave", "run-" + Guid.NewGuid().ToString("N")[..8]);
                Directory.CreateDirectory(runDir);
                string? ffmpeg = null;
                try { ffmpeg = sp.GetService<IAudioConverterService>()?.GetFfmpegPath(); } catch { }
                try
                {
                    return await tool.SaveMusicVideoAsync(videoId, runDir, ffmpeg, maxHeight, progress, ct).ConfigureAwait(false);
                }
                catch
                {
                    DeleteLater(runDir);
                    throw;
                }
            },
            async (track, file) =>
            {
                try
                {
                    return await Dispatcher.UIThread.InvokeAsync(async () =>
                    {
                        if (App.Services?.GetService<MainWindowViewModel>()?.Settings is not { } settings) return null;
                        var key = LyricsBackgroundOverrides.KeyForTrack(track);
                        await settings.SetLyricsBackgroundOverrideAsync(key, file);
                        // A music video plays in step whatever its length (an intro, an outro).
                        settings.SetLyricsBackgroundSyncMode(key, true);
                        return settings.GetLyricsBackgroundOverridePath(key);
                    });
                }
                finally
                {
                    // The copy lives under the data folder now; the run folder goes.
                    if (Path.GetDirectoryName(Path.GetDirectoryName(file)) is { } runDir) DeleteLater(runDir);
                }
            },
            (track, savedFile) =>
            {
                void Drop()
                {
                    if (App.Services?.GetService<MainWindowViewModel>()?.Settings is not { } settings) return;
                    var key = LyricsBackgroundOverrides.KeyForTrack(track);
                    // Only the saved copy: a clip the user chose for the song since then stays.
                    if (string.Equals(settings.GetLyricsBackgroundOverridePath(key), savedFile, StringComparison.OrdinalIgnoreCase))
                        settings.ClearLyricsBackgroundOverride(key); // deletes the file too
                }
                if (Dispatcher.UIThread.CheckAccess()) Drop();
                else Dispatcher.UIThread.Post(Drop);
            });
    }

    /// <summary>yt-dlp / ffmpeg may still hold a file for a moment after a cancel.</summary>
    private static void DeleteLater(string dir) => _ = Task.Run(async () =>
    {
        for (var i = 0; i < 40; i++)
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); return; }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            await Task.Delay(100);
        }
    });
}

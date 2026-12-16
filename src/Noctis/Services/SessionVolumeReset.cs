using System.Collections.Generic;
using System.IO;
using System.Runtime.Versioning;
using NAudio.CoreAudioApi;

namespace Noctis.Services;

/// <summary>
/// Puts the Windows volume of Noctis's own audio session back at 100 %, once per program and
/// output device. Up to 1.8.0 the user's volume rode that session (WindowsSessionVolume): the
/// slider at 50 left it at about 0.35. Windows remembers a session's level per program and
/// per device, so now that the engine applies the volume in its own output stage, the level
/// an older version left behind would be multiplied in a second time (slider 50 sounding like
/// slider 25) on every device it was used with. Each (program, device) is reset the first time
/// this version opens an output on it, and is remembered: from then on the level in the
/// Windows volume mixer is the user's own, and Noctis never writes it again. A device change
/// opens a new session on another device, which gets its own one reset.
/// Thread-safe; a null store path keeps the list in memory (tests).
/// </summary>
internal sealed class SessionVolumeReset
{
    /// <summary>The app's list; Program.Main points it at the data folder before the player is built.</summary>
    public static SessionVolumeReset Shared { get; set; } = new(null);

    private readonly string? _storePath;
    private readonly string _program;
    private readonly object _gate = new();
    private HashSet<string>? _done;

    public SessionVolumeReset(string? storePath, string? programPath = null)
    {
        _storePath = storePath;
        _program = programPath ?? Environment.ProcessPath ?? "";
    }

    /// <summary>
    /// The reset for the session of <paramref name="deviceId"/>: below 100 % it is set to 100 %.
    /// Remembered once the level was read (and, when low, written); a failed read or write is
    /// tried again at the next output open. Returns true when it wrote.
    /// </summary>
    public bool Apply(string? deviceId, Func<float> read, Action<float> write)
    {
        if (string.IsNullOrEmpty(deviceId)) return false;
        var key = _program + "\t" + deviceId;
        lock (_gate)
        {
            if (Load().Contains(key)) return false;
            float level;
            try
            {
                level = read();
                if (level < 0.999f) write(1f);
            }
            catch (Exception ex)
            {
                DebugLogger.Warn(DebugLogger.Category.Playback, "SessionVolume.ResetFailed", $"{ex.GetType().Name}: {ex.Message}");
                return false;
            }
            Remember(key);
            DebugLogger.Info(DebugLogger.Category.Playback, "SessionVolume.Reset",
                level < 0.999f ? $"leftover={level:0.000} -> 1" : "already 1");
            return level < 0.999f;
        }
    }

    /// <summary>
    /// <see cref="Apply"/> on this process's default session on <paramref name="device"/>: the
    /// session the engine's stream (and the shared Exclusive Mode fallback) joins, both opened
    /// without a session id. Never throws.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public void ApplyTo(MMDevice device)
    {
        string? id;
        try { id = device.ID; }
        catch { return; }
        Apply(id,
            () => device.AudioSessionManager.SimpleAudioVolume.Volume,
            level => device.AudioSessionManager.SimpleAudioVolume.Volume = level);
    }

    private void Remember(string key)
    {
        _done!.Add(key);
        if (_storePath == null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_storePath)!);
            File.AppendAllText(_storePath, key + "\n");
        }
        catch { /* best effort: this run still remembers it */ }
    }

    private HashSet<string> Load()
    {
        if (_done != null) return _done;
        _done = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (_storePath == null) return _done;
        try
        {
            if (!File.Exists(_storePath)) return _done;
            foreach (var line in File.ReadLines(_storePath))
                if (line.Contains('\t')) _done.Add(line);
        }
        catch { /* unreadable: every device is reset once more */ }
        return _done;
    }
}

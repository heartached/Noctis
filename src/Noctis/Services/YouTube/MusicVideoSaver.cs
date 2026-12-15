using Noctis.Models;

namespace Noctis.Services.YouTube;

/// <summary>
/// "Save this video" (Discord 11-29, Duckyvictus: "a button that lets you cache specific videos
/// you want ... like having separate lyrics files but for background videos"). The song's YouTube
/// video (the user's choice or the automatic match) is downloaded once, video only, at the Video
/// quality's height, and kept as the song's own lyrics background video under the data folder
/// (the same place and path the dialog's Download and the Lyrics Background Video picker use), set
/// to play in step: from then on it plays from the file like a song's own clip, offline, with no
/// stream. "Remove saved video" deletes it and the stream plays again. The choice keeps the saved
/// file's path (<see cref="MusicVideoChoice.SavedFile"/>) so the Music videos card can count them.
/// </summary>
public sealed class MusicVideoSaver
{
    /// <summary>Downloads a video id at a height into a temp folder; returns the file (the app: yt-dlp).</summary>
    public delegate Task<string> Downloader(string videoId, int maxHeight, IProgress<double>? progress, CancellationToken ct);

    /// <summary>Keeps a downloaded file as the song's own clip, in step; returns where it is now.</summary>
    public delegate Task<string?> Keeper(Track track, string downloadedFile);

    /// <summary>Lets a saved copy go: the song's own-clip entry and the file, but only while the
    /// entry is still that copy (a clip the user chose themselves is never touched).</summary>
    public delegate void Dropper(Track track, string savedFile);

    private readonly MusicVideoStreamService _service;
    private readonly MusicVideoChoiceStore _store;
    private readonly Downloader _download;
    private readonly Keeper _keep;
    private readonly Dropper _drop;

    public MusicVideoSaver(MusicVideoStreamService service, MusicVideoChoiceStore store, Downloader download, Keeper keep, Dropper drop)
    {
        _service = service;
        _store = store;
        _download = download;
        _keep = keep;
        _drop = drop;
        service.SavedCopyReleased += (_, e) =>
        {
            _drop(e.Track, e.File);
            Changed?.Invoke(this, e.Track.Id);
        };
    }

    /// <summary>A song's video was saved or removed.</summary>
    public event EventHandler<Guid>? Changed;

    /// <summary>The YouTube video the song plays (its choice), or null (none, or "no video").</summary>
    public string? VideoIdFor(Track track) =>
        _store.Get(track.Id) is { Kind: MusicVideoChoiceKind.Video, VideoId: { Length: > 0 } id } ? id : null;

    /// <summary>The song's saved copy, when its file is still there.</summary>
    public string? SavedFileFor(Track track) =>
        _store.Get(track.Id)?.SavedFile is { Length: > 0 } path && File.Exists(path) ? path : null;

    public bool CanSave(Track track) => !track.IsRemoteStream && VideoIdFor(track) != null && SavedFileFor(track) == null;

    /// <summary>Downloads the song's video and keeps it as the song's own clip. Throws on failure
    /// (the dialog says why) and on cancellation; nothing is kept then.</summary>
    public async Task SaveAsync(Track track, int maxHeight, IProgress<double>? progress, CancellationToken ct)
    {
        var videoId = VideoIdFor(track) ?? throw new InvalidOperationException("The song has no YouTube video.");
        var file = await _download(videoId, maxHeight, progress, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var kept = await _keep(track, file).ConfigureAwait(false);
        if (kept is null) throw new IOException("The video could not be kept.");
        // The choice may have changed meanwhile (the dialog); the saved file belongs to this id.
        if (_store.Get(track.Id) is { } choice && choice.VideoId == videoId)
        {
            choice.SavedFile = kept;
            choice.SavedVideoId = videoId;
            _store.Set(choice);
        }
        else
        {
            // Picked away while it downloaded: the copy is not this song's video any more.
            _drop(track, kept);
        }
        Changed?.Invoke(this, track.Id);
    }

    /// <summary>"Remove saved video": the copy goes, the song streams its video again.</summary>
    public void Remove(Track track)
    {
        var choice = _store.Get(track.Id);
        if (choice?.SavedFile is not { } file) return;
        _drop(track, file);
        choice.SavedFile = null;
        choice.SavedVideoId = null;
        _store.Set(choice);
        Changed?.Invoke(this, track.Id);
    }

    /// <summary>The saved videos still on disk and their total size (the Music videos card).</summary>
    public (int Count, long Bytes) Usage()
    {
        int count = 0;
        long bytes = 0;
        foreach (var c in _store.All())
        {
            if (c.SavedFile is not { Length: > 0 } path) continue;
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists) continue;
                count++;
                bytes += info.Length;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return (count, bytes);
    }
}

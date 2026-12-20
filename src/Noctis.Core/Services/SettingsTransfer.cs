using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Noctis.Models;

namespace Noctis.Services;

/// <summary>
/// GitHub #312: Settings › Advanced › Export / Import Settings. The settings alone go into a file
/// (no library, covers or playlists) and can be taken into another data folder or computer. What
/// belongs to the computer, the library or an account never leaves and is never replaced:
/// <see cref="KeptOnThisComputer"/>, which includes every sign-in the app protects at rest
/// (<see cref="PersistenceService"/>: Last.fm, ListenBrainz, the remote sources' passwords).
/// </summary>
public static class SettingsTransfer
{
    /// <summary>The file's "format" value: anything else is not a settings file.</summary>
    public const string FormatName = "noctis-settings";
    public const int FormatVersion = 1;

    /// <summary>Beside settings.json: the settings an import replaced, as an export (so Import takes them back).</summary>
    public const string BackupFileName = "settings.before-import.json";

    /// <summary>A settings file is tens of KB; anything this big is not one.</summary>
    internal const long MaxFileBytes = 8L * 1024 * 1024;

    /// <summary>
    /// Settings that are neither exported nor imported. This computer keeps its own.
    /// </summary>
    internal static readonly HashSet<string> KeptOnThisComputer = new(StringComparer.Ordinal)
    {
        // Sign-ins and accounts: the secrets themselves (protected at rest), the copies kept for
        // other computers, and what goes with them (an account name without its sign-in is half one).
        nameof(AppSettings.LastFmSessionKey), nameof(AppSettings.LastFmUsername),
        nameof(AppSettings.ListenBrainzToken), nameof(AppSettings.ListenBrainzUsername), nameof(AppSettings.ListenBrainzApiUrl),
        nameof(AppSettings.OtherComputerSecrets),
        nameof(AppSettings.SourceConnections),
        nameof(AppSettings.FanartApiKey), nameof(AppSettings.TheAudioDbApiKey),
        nameof(AppSettings.LastFmScrobblingEnabled), nameof(AppSettings.ListenBrainzScrobblingEnabled),
        nameof(AppSettings.LastFmPlayCountSync), nameof(AppSettings.ListenBrainzPlayCountSync),
        nameof(AppSettings.LastFmPlayCountSyncedUtc), nameof(AppSettings.ListenBrainzPlayCountSyncedUtc),
        nameof(AppSettings.LastFmTasteEnabled),
        // This computer: its sync identity, the servers it runs, how it starts and updates.
        nameof(AppSettings.SyncEnabled), nameof(AppSettings.SyncTurnedOffByUser),
        nameof(AppSettings.SyncDeviceName), nameof(AppSettings.SyncDeviceId),
        nameof(AppSettings.NoctisServerEnabled), nameof(AppSettings.NoctisServerPort), nameof(AppSettings.NoctisServerPublicUrl),
        nameof(AppSettings.LocalApiEnabled), nameof(AppSettings.LocalApiPort),
        nameof(AppSettings.WebRemoteEnabled), nameof(AppSettings.WebRemotePort),
        // Where Discord covers are hosted: a file from somebody else must not point it at their server.
        nameof(AppSettings.LoonServerUrl),
        nameof(AppSettings.IncludePrereleaseUpdates), nameof(AppSettings.AutoInstallUpdates),
        nameof(AppSettings.Volume),
        // Plugins: installed per data folder, and what they may do is a decision made there.
        nameof(AppSettings.DisabledPlugins), nameof(AppSettings.SidebarHiddenPlugins),
        nameof(AppSettings.CommunityPluginsEnabled), nameof(AppSettings.PluginPermissionGrants),
        nameof(AppSettings.PluginSettingValues), nameof(AppSettings.VerifiedOfficialPlugins),
        // Folders and files on this computer's disks, or in this data folder.
        nameof(AppSettings.MusicFolders), nameof(AppSettings.FolderRules), nameof(AppSettings.ExcludedFilePaths),
        nameof(AppSettings.HiddenLibraryFolders), nameof(AppSettings.OrganizeTargetRoot),
        nameof(AppSettings.YouTubeDownloadFolder), nameof(AppSettings.LyricsFolder), nameof(AppSettings.PlaybackBarTrashFolder),
        nameof(AppSettings.BackupFolder),
        nameof(AppSettings.ProfileAvatarPath), nameof(AppSettings.LyricsBackgroundMediaPath), nameof(AppSettings.LyricsBackgroundMediaOn),
        nameof(AppSettings.LyricsBackgroundMediaOverrides), nameof(AppSettings.ShareLyricsPageBackgroundPath),
        nameof(AppSettings.PhoneLibrarySource), nameof(AppSettings.PhoneLibraryRows), nameof(AppSettings.PhoneAllMusic),
        nameof(AppSettings.PhoneScanSchedule), nameof(AppSettings.PhoneLastScanUtc),
        // The library's own: songs, albums and playlists by id.
        nameof(AppSettings.PinnedAlbumIds), nameof(AppSettings.PinnedArtistNames), nameof(AppSettings.PinnedTrackIds),
        nameof(AppSettings.AlbumLinks), nameof(AppSettings.AlbumSongLinks), nameof(AppSettings.LinkedReleases),
        nameof(AppSettings.PlaybackBarQuickPlaylistIds),
        nameof(AppSettings.ScrobbleExcludedKeys), nameof(AppSettings.LyricsBackgroundSyncModes),
        nameof(AppSettings.LocalMusicVideoOffsets), nameof(AppSettings.AlbumCarouselStyleOverrides),
        // What this data folder's library and files went through (one-time passes), and the versions that saved it.
        // (ThemeV2Migrated, SidebarGenresDefaultApplied and LyricsBehindSidebarDefaultApplied travel with
        // the theme, the sidebar and the lyrics page they describe.)
        nameof(AppSettings.MetadataSchemaVersion), nameof(AppSettings.PlayCountRepairVersion), nameof(AppSettings.ArtistCreditJoin),
        nameof(AppSettings.WrittenByVersion), nameof(AppSettings.NewerVersionNoticeShownFor), nameof(AppSettings.WhatsNewSeenVersion),
    };

    // Readable in a text editor (names in any language as they are): a file, never a web page.
    private static readonly JsonSerializerOptions FileOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>Every setting the file carries, with its name in the file.</summary>
    private static readonly (PropertyInfo Prop, string Key)[] Transferable = typeof(AppSettings)
        .GetProperties(BindingFlags.Public | BindingFlags.Instance)
        .Where(p => p.CanRead && p.CanWrite && p.GetIndexParameters().Length == 0
                    && p.GetCustomAttribute<JsonIgnoreAttribute>() is null
                    && p.GetCustomAttribute<JsonExtensionDataAttribute>() is null
                    && !KeptOnThisComputer.Contains(p.Name)
                    && !PersistenceService.ComputerLocalSettings.Contains(p.Name))
        .Select(p => (p, p.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name
                         ?? JsonNamingPolicy.CamelCase.ConvertName(p.Name)))
        .ToArray();

    /// <summary>Names of the settings a file carries (tests).</summary>
    internal static IEnumerable<string> TransferableNames => Transferable.Select(t => t.Prop.Name);

    /// <summary>The settings file for <paramref name="settings"/>.</summary>
    public static byte[] Export(AppSettings settings, string? appVersion)
    {
        var all = JsonSerializer.SerializeToNode(settings, PersistenceService.JsonOptions) as JsonObject ?? new JsonObject();
        var picked = new JsonObject();
        foreach (var (_, key) in Transferable)
            if (all.TryGetPropertyValue(key, out var value))
                picked[key] = value?.DeepClone();
        var root = new JsonObject
        {
            ["format"] = FormatName,
            ["formatVersion"] = FormatVersion,
            ["exportedBy"] = appVersion ?? "",
            ["exportedUtc"] = DateTime.UtcNow,
            ["settings"] = picked,
        };
        return JsonSerializer.SerializeToUtf8Bytes(root, FileOptions);
    }

    /// <summary>A settings file read back: its values, and which settings it named.</summary>
    public sealed class Imported
    {
        internal Imported(AppSettings values, IReadOnlyList<PropertyInfo> present)
        {
            Values = values;
            Present = present;
        }

        internal AppSettings Values { get; }
        internal IReadOnlyList<PropertyInfo> Present { get; }

        /// <summary>How many settings the file carries.</summary>
        public int Count => Present.Count;
    }

    /// <summary>The settings in <paramref name="file"/>; null when it is not a Noctis settings file
    /// (another file, damaged, too big, or values of the wrong kind).</summary>
    public static Imported? Read(byte[] file)
    {
        if (file is null || file.Length == 0 || file.Length > MaxFileBytes) return null;
        try
        {
            if (JsonNode.Parse(file) is not JsonObject root
                || root["format"] is not JsonValue format || !format.TryGetValue<string>(out var name)
                || !string.Equals(name, FormatName, StringComparison.Ordinal)
                || root["settings"] is not JsonObject settings)
                return null;
            if (settings.Deserialize<AppSettings>(PersistenceService.JsonOptions) is not { } values) return null;
            // A file from a newer Noctis may name settings this one does not have: they are left out.
            var present = Transferable.Where(t => settings.ContainsKey(t.Key)).Select(t => t.Prop).ToList();
            return new Imported(values, present);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException
                                   or FormatException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>Puts the file's settings onto <paramref name="target"/> (the settings as saved);
    /// everything the file does not name, and everything kept on this computer, stays.</summary>
    public static void ApplyTo(AppSettings target, Imported imported)
    {
        foreach (var prop in imported.Present)
            prop.SetValue(target, prop.GetValue(imported.Values));
        target.ClampToValidRanges();
    }
}

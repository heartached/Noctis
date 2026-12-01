using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Noctis.Services;

/// <summary>
/// Who is reading the data folder, and how this computer protects its secrets (GitHub #230).
/// A data folder on a music drive can be opened from several computers or Windows users;
/// Windows DPAPI only lets the computer and user that protected a secret read it back, so
/// everything kept per computer is filed under <see cref="ComputerId"/>.
/// Tests subclass it to act as two computers sharing one folder.
/// </summary>
internal class SecretProtector
{
    /// <summary>This process's protector: DPAPI on Windows, the OS key store on macOS and Linux.</summary>
    public static SecretProtector Current { get; } = new(OsKeyStore.ForThisPlatform());

    /// <summary>A sign-in encrypted with the key kept in the OS secret store (macOS, Linux).</summary>
    public const string KeyringPrefix = "enc:keyring:";

    /// <summary>The OS store's entry that holds this user's key (never a sign-in itself).</summary>
    internal const string KeyName = "data-key";

    private readonly IOsKeyStore? _keyStore;
    private readonly object _keyGate = new();
    private byte[]? _key;
    // Asked once per run: a key found; none there yet (a save may make one); or the store
    // cannot be used (missing, locked past the timeout, refused), so this run stays plain.
    private bool _keyUnavailable, _keyMissing;
    // A value under a key this run could not find: a new key must not replace that one
    // (the store may only be refusing to answer now), or the value could never be read again.
    private bool _unreadableSeen;

    /// <summary>DPAPI on Windows; plain text, owner-only, elsewhere (as before the key store).</summary>
    public SecretProtector() { }

    /// <param name="keyStore">The OS secret store (Keychain, Secret Service); null = none.</param>
    internal SecretProtector(IOsKeyStore? keyStore) => _keyStore = keyStore;

    /// <summary>A value some protector made (not plain text this one can pass through).</summary>
    internal static bool IsProtectedValue(string? value) =>
        value is not null && (value.StartsWith("enc:dpapi:", StringComparison.Ordinal) || value.StartsWith(KeyringPrefix, StringComparison.Ordinal));

    private static readonly Lazy<string> s_computerId = new(ComputeComputerId);

    /// <summary>Stable id of this computer and user: a hash, so the file never names either.</summary>
    public virtual string ComputerId => s_computerId.Value;

    /// <summary>
    /// The value as it may be written to the data folder. With an OS key store: encrypted
    /// (AES-GCM) with the key kept there. When the store cannot be used (none installed, locked,
    /// no session: headless Linux, SSH, Docker), the value stays plain as before (the data folder
    /// is owner-only), so nothing ever stops working because of the store.
    /// </summary>
    public virtual string Protect(string value)
    {
        if (_keyStore is null) return PersistenceService.ProtectSecret(value);
        if (string.IsNullOrEmpty(value) || IsProtectedValue(value)) return value;
        if (Key(create: true) is not { } key) return value;
        var plain = Encoding.UTF8.GetBytes(value);
        var nonce = RandomNumberGenerator.GetBytes(AesGcm.NonceByteSizes.MaxSize);
        var tag = new byte[AesGcm.TagByteSizes.MaxSize];
        var cipher = new byte[plain.Length];
        using (var aes = new AesGcm(key, tag.Length)) aes.Encrypt(nonce, plain, cipher, tag);
        return KeyringPrefix + Convert.ToBase64String([.. nonce, .. tag, .. cipher]);
    }

    /// <summary>
    /// The plain value, or "" when it cannot be read here (another computer's or user's copy, or
    /// the key store cannot be read now). An unreadable copy is kept on disk by the callers (see
    /// <see cref="PersistenceService"/>), so a store that answers again later still finds it.
    /// </summary>
    public virtual string Unprotect(string value)
    {
        if (value is null || !value.StartsWith(KeyringPrefix, StringComparison.Ordinal))
            return PersistenceService.UnprotectSecret(value!);
        if (Key(create: false) is not { } key)
        {
            lock (_keyGate) _unreadableSeen = true;
            return string.Empty;
        }
        try
        {
            var bytes = Convert.FromBase64String(value[KeyringPrefix.Length..]);
            var nonceSize = AesGcm.NonceByteSizes.MaxSize;
            var tagSize = AesGcm.TagByteSizes.MaxSize;
            if (bytes.Length < nonceSize + tagSize) return string.Empty;
            var plain = new byte[bytes.Length - nonceSize - tagSize];
            using var aes = new AesGcm(key, tagSize);
            aes.Decrypt(bytes.AsSpan(0, nonceSize), bytes.AsSpan(nonceSize + tagSize), bytes.AsSpan(nonceSize, tagSize), plain);
            return Encoding.UTF8.GetString(plain);
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
            return string.Empty;
        }
    }

    /// <summary>Whether this protector uses an OS key store (macOS, Linux).</summary>
    internal bool UsesKeyStore => _keyStore is not null;

    /// <summary>
    /// Asks the key store on a pool thread, once per run, so the caller (the settings read at
    /// start, on the UI thread) only awaits it: a store that answers slowly or not at all
    /// (an unlock prompt, a hung D-Bus) never freezes a window, and is cut at the store's timeout.
    /// </summary>
    internal Task PrepareKeyAsync(bool create)
    {
        if (_keyStore is null) return Task.CompletedTask;
        lock (_keyGate)
            if (_key is not null || _keyUnavailable || (!create && _keyMissing)) return Task.CompletedTask;
        return Task.Run(() => Key(create));
    }

    /// <summary>
    /// The user's key from the OS store, asked for once per run; with <paramref name="create"/>
    /// a new random one is stored when there is none, and used only once it reads back. Null when
    /// there is none or the store cannot be used; the latter is logged once (never with the key)
    /// and ends the store's use for this run, so a failing store costs one timeout, not one per value.
    /// </summary>
    private byte[]? Key(bool create)
    {
        lock (_keyGate)
        {
            if (_key is not null) return _key;
            if (_keyUnavailable || (!create && _keyMissing)) return null;
            try
            {
                var stored = _keyStore!.Read(KeyName);
                if (stored is null)
                {
                    if (!create)
                    {
                        _keyMissing = true;
                        return null;
                    }
                    if (_unreadableSeen) return Unavailable("no key found for values saved under one");
                    var fresh = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
                    if (_keyStore.Write(KeyName, fresh)) stored = _keyStore.Read(KeyName);
                }
                byte[]? key = null;
                try { if (stored is not null) key = Convert.FromBase64String(stored.Trim()); }
                catch (FormatException) { key = null; }
                if (key is { Length: 32 }) return _key = key;
                return Unavailable("it did not keep a usable key");
            }
            catch (OsKeyStoreUnavailableException ex)
            {
                return Unavailable(ex.Message);
            }
        }
    }

    private byte[]? Unavailable(string why)
    {
        _keyUnavailable = true;
        DebugLog.Write("Persistence", $"The system key store (Keychain / Secret Service) cannot be used now ({why}); " +
                                      "sign-ins stay in the owner-only data folder as before.");
        return null;
    }

    private static string ComputeComputerId()
    {
        string machine = "", user = "";
        if (OperatingSystem.IsWindows())
        {
            try
            {
                using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
                machine = key?.GetValue("MachineGuid") as string ?? "";
            }
            catch { /* falls back to the machine name */ }
            try { user = System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value ?? ""; }
            catch { /* falls back to the user name */ }
        }
        if (machine.Length == 0) machine = Environment.MachineName;
        if (user.Length == 0) user = Environment.UserName;
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes("noctis-computer|" + machine + "|" + user));
        return Convert.ToHexString(hash, 0, 8).ToLowerInvariant();
    }
}

/// <summary>
/// <c>computers.json</c> in the data folder (GitHub #230): one slot per computer and Windows user
/// that opens the folder, under <see cref="SecretProtector.ComputerId"/>. Each slot holds that
/// computer's protected sign-ins (<c>"secrets"</c>) and the settings that only make sense on that
/// computer (<c>"settings"</c>: window places, output device, interface size).
///
/// A file of its own, not a part of settings.json: Noctis 1.6.7–1.6.9 rewrite settings.json
/// without the keys they do not know, but never touch this file, so a computer still running
/// one of them cannot sign the other computer out. A computer only ever changes its own slot;
/// the other slots and anything else in the file are written back as they were.
/// </summary>
internal static class ComputerStore
{
    public const string FileName = "computers.json";
    private const string ComputersKey = "computers";
    public const string SecretsKey = "secrets";
    public const string SettingsKey = "settings";

    private static readonly object s_lock = new();
    private static readonly JsonSerializerOptions s_write = new() { WriteIndented = true };

    /// <summary>A copy of this computer's slot, or null when it has none (or the file is unreadable).</summary>
    public static JsonObject? ReadSlot(string dataDirectory, string computerId)
    {
        lock (s_lock)
            return ReadFile(Path.Combine(dataDirectory, FileName))?[ComputersKey]?[computerId] is JsonObject slot
                ? (JsonObject)slot.DeepClone()
                : null;
    }

    /// <summary>
    /// Changes this computer's slot in place and writes the file back (atomically, and only when
    /// something changed). An emptied slot is removed. A damaged file is left alone.
    /// </summary>
    public static void UpdateSlot(string dataDirectory, string computerId, Action<JsonObject> change)
    {
        var path = Path.Combine(dataDirectory, FileName);
        lock (s_lock)
        {
            JsonObject root;
            if (File.Exists(path))
            {
                if (ReadFile(path) is not { } existing)
                {
                    DebugLog.Write("Persistence", $"{FileName} could not be read; left as it is.");
                    return;
                }
                root = existing;
            }
            else root = new JsonObject();

            var before = root.ToJsonString();
            if (root[ComputersKey] is not JsonObject computers)
                root[ComputersKey] = computers = new JsonObject();
            if (computers[computerId] is not JsonObject slot)
                slot = new JsonObject();
            else
                computers.Remove(computerId);

            change(slot);
            foreach (var key in slot.Where(p => p.Value is JsonObject { Count: 0 }).Select(p => p.Key).ToList())
                slot.Remove(key);
            if (slot.Count > 0) computers[computerId] = slot;

            if (root.ToJsonString() == before) return;
            if (computers.Count == 0 && root.Count == 1 && !File.Exists(path)) return;

            Directory.CreateDirectory(dataDirectory);
            var temp = path + ".tmp";
            File.WriteAllText(temp, root.ToJsonString(s_write));
            PersistenceService.TryRestrictToOwner(temp, isDirectory: false);
            File.Move(temp, path, overwrite: true);
        }
    }

    /// <summary>Plain value of <paramref name="field"/> among this computer's secrets, or "".</summary>
    public static string ReadSecret(JsonObject? slot, string field, SecretProtector protector) =>
        slot?[SecretsKey]?[field] is JsonValue v && v.TryGetValue<string>(out var stored) && stored.Length > 0
            ? protector.Unprotect(stored)
            : string.Empty;

    /// <summary>
    /// Sets (or with an empty <paramref name="plain"/>, removes) one secret in <paramref name="slot"/>.
    /// The stored copy is kept when it still holds the same value: DPAPI output differs on every
    /// call, so re-protecting would rewrite the file on every save. Returns the stored copy.
    /// </summary>
    public static string WriteSecret(JsonObject slot, string field, string plain, SecretProtector protector)
    {
        if (slot[SecretsKey] is not JsonObject secrets)
            slot[SecretsKey] = secrets = new JsonObject();
        if (string.IsNullOrEmpty(plain))
        {
            secrets.Remove(field);
            return string.Empty;
        }
        // A plain copy (from before the key store, or written while it was unavailable) is
        // protected again here, so it moves under the key at the next save.
        if (secrets[field] is JsonValue v && v.TryGetValue<string>(out var stored) && stored.Length > 0
            && SecretProtector.IsProtectedValue(stored) && protector.Unprotect(stored) == plain)
            return stored;
        var protectedValue = protector.Protect(plain);
        secrets[field] = protectedValue;
        return protectedValue;
    }

    private static JsonObject? ReadFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            return JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}

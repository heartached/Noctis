using System.Text.Json.Nodes;
using Noctis.Models;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Sign-ins at rest on macOS and Linux: the OS secret store (Keychain, Secret Service) holds one
/// random key and the data folder holds the sign-ins encrypted with it. Never a lock-out: with
/// no store (headless, no keyring daemon, SSH, Docker) everything works as before (owner-only
/// file); a plain value from before is read and moved under the key at the next save; a store
/// that cannot be read for a while signs nothing out for good. The store is a fake here, so the
/// rules run on Windows too; the real tools are exercised in WSL (see the report).
/// </summary>
public class OsKeyStoreProtectorTests : IDisposable
{
    private const string Secret = "lastfm-session-0123456789abcdef";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "NoctisTests", "keystore-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    /// <summary>An OS store that can be switched off (locked, gone) and counts what it holds.</summary>
    private sealed class FakeStore : IOsKeyStore
    {
        public readonly Dictionary<string, string> Items = new();
        public bool Available = true;
        public int Reads, Writes;
        public string? Read(string name) { Reads++; return Available && Items.TryGetValue(name, out var v) ? v : null; }
        public bool Write(string name, string value) { Writes++; if (!Available) return false; Items[name] = value; return true; }
    }

    private sealed class Pc(IOsKeyStore? store) : SecretProtector(store)
    {
        public override string ComputerId => "pc-test";
    }

    private PersistenceService On(SecretProtector protector) => new(_root) { Protector = protector, RunningVersion = "1.7.4" };

    private string Files() =>
        string.Concat(Directory.GetFiles(_root, "*.json", SearchOption.AllDirectories).Select(File.ReadAllText));

    [Fact]
    public void Protect_EncryptsUnderTheStoredKey_AndReadsBack()
    {
        var store = new FakeStore();
        var pc = new Pc(store);

        var stored = pc.Protect(Secret);

        Assert.StartsWith(SecretProtector.KeyringPrefix, stored);
        Assert.DoesNotContain(Secret, stored);
        Assert.Equal(Secret, pc.Unprotect(stored));
        // The store holds one key, never the sign-in itself.
        Assert.Single(store.Items);
        Assert.DoesNotContain(Secret, store.Items.Values.Single());
        // A second computer (its own key) cannot read it.
        Assert.Equal(string.Empty, new Pc(new FakeStore()).Unprotect(stored));
    }

    [Fact]
    public void NoStore_KeepsTodaysPlainValue()
    {
        var pc = new Pc(new FakeStore { Available = false });
        Assert.Equal(Secret, pc.Protect(Secret));
        Assert.Equal(Secret, pc.Unprotect(Secret));
    }

    [Fact]
    public void TheKeyIsAskedForOnce_PerProcess()
    {
        var store = new FakeStore();
        var pc = new Pc(store);
        for (var i = 0; i < 5; i++) pc.Unprotect(pc.Protect(Secret + i));
        Assert.Equal(1, store.Writes);
        Assert.True(store.Reads <= 2, $"{store.Reads} reads");
    }

    [Fact]
    public async Task APlainValueFromBefore_IsReadAndMovedUnderTheKey_AtTheNextSave()
    {
        // Saved by a build (or a session) without the store: plain text on disk.
        var before = On(new Pc(new FakeStore { Available = false }));
        var s = await before.LoadSettingsAsync();
        s.LastFmSessionKey = Secret;
        await before.SaveSettingsAsync(s);
        Assert.Contains(Secret, Files());

        var store = new FakeStore();
        var now = On(new Pc(store));
        var loaded = await now.LoadSettingsAsync();
        Assert.Equal(Secret, loaded.LastFmSessionKey);
        await now.SaveSettingsAsync(loaded);

        Assert.DoesNotContain(Secret, Files());
        Assert.Equal(Secret, (await On(new Pc(store)).LoadSettingsAsync()).LastFmSessionKey);
    }

    [Fact]
    public async Task AStoreThatCannotBeReadForAWhile_LosesNothing()
    {
        var store = new FakeStore();
        var first = On(new Pc(store));
        var s = await first.LoadSettingsAsync();
        s.LastFmSessionKey = Secret;
        s.ListenBrainzToken = "lb-token-abcdef0123456789";
        await first.SaveSettingsAsync(s);

        // Locked keyring / no session at the next start: reads as signed out, and that start saves.
        store.Available = false;
        var locked = On(new Pc(store));
        var whileLocked = await locked.LoadSettingsAsync();
        Assert.Equal(string.Empty, whileLocked.LastFmSessionKey);
        await locked.SaveSettingsAsync(whileLocked);
        Assert.DoesNotContain(Secret, Files());

        // The store answers again: the sign-ins are back.
        store.Available = true;
        var back = await On(new Pc(store)).LoadSettingsAsync();
        Assert.Equal(Secret, back.LastFmSessionKey);
        Assert.Equal("lb-token-abcdef0123456789", back.ListenBrainzToken);
    }

    [Fact]
    public void ComputerSlot_APlainCopy_IsProtectedOnRewrite()
    {
        var pc = new Pc(new FakeStore());
        var slot = new JsonObject { [ComputerStore.SecretsKey] = new JsonObject { ["tidal"] = Secret } };

        var stored = ComputerStore.WriteSecret(slot, "tidal", Secret, pc);

        Assert.StartsWith(SecretProtector.KeyringPrefix, stored);
        Assert.Equal(Secret, ComputerStore.ReadSecret(slot, "tidal", pc));
    }
}

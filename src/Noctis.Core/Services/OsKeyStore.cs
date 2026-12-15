using System.Diagnostics;

namespace Noctis.Services;

/// <summary>
/// The operating system's own secret store, as <see cref="SecretProtector"/> uses it on macOS
/// and Linux (Windows has DPAPI): it holds one random key per user, never the secrets themselves,
/// which stay in the data folder encrypted with that key. Every call is bounded by
/// <see cref="OsKeyStore.Timeout"/>; see <see cref="SecretProtector"/> for what a failure means.
/// </summary>
internal interface IOsKeyStore
{
    /// <summary>The stored value, or null when there is none. Throws
    /// <see cref="OsKeyStoreUnavailableException"/> when the store cannot be asked (missing, timed out).</summary>
    string? Read(string name);

    /// <summary>Stores (or replaces) the value; false when the store refused it. Throws
    /// <see cref="OsKeyStoreUnavailableException"/> as <see cref="Read"/> does.</summary>
    bool Write(string name, string value);
}

/// <summary>The store cannot be used now: its tool is missing, failed to start, or ran past the timeout.</summary>
internal sealed class OsKeyStoreUnavailableException(string message) : Exception(message);

/// <summary>The store for this OS: Keychain on macOS, the Secret Service on Linux, none elsewhere.</summary>
internal static class OsKeyStore
{
    public static IOsKeyStore? ForThisPlatform() =>
        OperatingSystem.IsMacOS() ? new MacKeychainStore()
        : OperatingSystem.IsLinux() ? new SecretServiceStore()
        : null;

    /// <summary>
    /// A tool run with the secret (if any) on stdin, never on its command line, where other users
    /// could read it in the process list. Its output, or null when it exits non-zero (for a
    /// lookup: no such item). Throws <see cref="OsKeyStoreUnavailableException"/> when the tool
    /// is missing or cannot start, and when it runs past <paramref name="timeout"/> (a store
    /// waiting on an unlock prompt, a hung D-Bus): the process is then killed.
    /// </summary>
    internal static string? Run(string tool, IReadOnlyList<string> args, string? stdin, TimeSpan timeout)
    {
        Process? p;
        var psi = new ProcessStartInfo(tool)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        try { p = Process.Start(psi); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            throw new OsKeyStoreUnavailableException($"{Path.GetFileName(tool)} is not available");
        }
        if (p is null) throw new OsKeyStoreUnavailableException($"{Path.GetFileName(tool)} did not start");
        using (p)
        {
            var stdout = p.StandardOutput.ReadToEndAsync();
            _ = p.StandardError.ReadToEndAsync();
            try
            {
                if (stdin is not null) p.StandardInput.Write(stdin);
                p.StandardInput.Close();
            }
            catch (IOException) { /* it exited early: its exit code says why */ }
            if (!p.WaitForExit((int)timeout.TotalMilliseconds))
            {
                try { p.Kill(entireProcessTree: true); } catch { /* already gone */ }
                throw new OsKeyStoreUnavailableException($"{Path.GetFileName(tool)} timed out after {timeout.TotalSeconds:0} s");
            }
            return p.ExitCode == 0 ? stdout.GetAwaiter().GetResult() : null;
        }
    }

    /// <summary>Hard limit on each store call: past it the tool is killed and the store is not used this run.</summary>
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);
}

/// <summary>Linux: the Secret Service (GNOME Keyring, KWallet) through libsecret's <c>secret-tool</c>,
/// which reads the value to store from stdin.</summary>
internal sealed class SecretServiceStore : IOsKeyStore
{
    public string? Read(string name)
    {
        var text = OsKeyStore.Run("secret-tool", new[] { "lookup", "application", "noctis", "name", name }, null, OsKeyStore.Timeout);
        return string.IsNullOrEmpty(text) ? null : text.TrimEnd('\n', '\r');
    }

    public bool Write(string name, string value)
        => OsKeyStore.Run("secret-tool", new[] { "store", "--label=Noctis " + name, "application", "noctis", "name", name }, value, OsKeyStore.Timeout) is not null;
}

/// <summary>
/// macOS: the login Keychain through <c>/usr/bin/security</c>. Reading names only the item;
/// writing goes through <c>security -i</c>, whose command arrives on stdin, so the value is
/// never on a command line. Only values made of base64 characters are written (the key this
/// app keeps there), so no quoting can break the command.
/// </summary>
internal sealed class MacKeychainStore : IOsKeyStore
{
    private const string Tool = "/usr/bin/security";
    private const string Service = "Noctis";

    public string? Read(string name)
    {
        var text = OsKeyStore.Run(Tool, new[] { "find-generic-password", "-s", Service, "-a", name, "-w" }, null, OsKeyStore.Timeout);
        return string.IsNullOrEmpty(text) ? null : text.TrimEnd('\n', '\r');
    }

    public bool Write(string name, string value)
    {
        if (!IsPlain(name) || !value.All(c => char.IsAsciiLetterOrDigit(c) || c is '+' or '/' or '=')) return false;
        return OsKeyStore.Run(Tool, new[] { "-i" }, $"add-generic-password -U -s {Service} -a {name} -w {value}\n", OsKeyStore.Timeout) is not null;
    }

    private static bool IsPlain(string s) => s.Length > 0 && s.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
}

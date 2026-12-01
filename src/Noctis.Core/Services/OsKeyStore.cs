using System.Diagnostics;

namespace Noctis.Services;

/// <summary>
/// The operating system's own secret store, as <see cref="SecretProtector"/> uses it on macOS
/// and Linux (Windows has DPAPI): it holds one random key per user, never the secrets themselves,
/// which stay in the data folder encrypted with that key. Both calls answer "not available"
/// (null / false) on any failure, quickly: no store, a locked one, no D-Bus session, a timeout.
/// </summary>
internal interface IOsKeyStore
{
    /// <summary>The stored value, or null when there is none or the store cannot be read now.</summary>
    string? Read(string name);

    /// <summary>Stores (or replaces) the value; false when the store cannot be written now.</summary>
    bool Write(string name, string value);
}

/// <summary>The store for this OS: Keychain on macOS, the Secret Service on Linux, none elsewhere.</summary>
internal static class OsKeyStore
{
    public static IOsKeyStore? ForThisPlatform() =>
        OperatingSystem.IsMacOS() ? new MacKeychainStore()
        : OperatingSystem.IsLinux() ? new SecretServiceStore()
        : null;

    /// <summary>A tool run with the secret (if any) on stdin, never on its command line, where
    /// other users could read it in the process list. Null on a failure, a non-zero exit or a timeout.</summary>
    internal static string? Run(string tool, IReadOnlyList<string> args, string? stdin, TimeSpan timeout)
    {
        try
        {
            var psi = new ProcessStartInfo(tool)
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            if (p is null) return null;
            var stdout = p.StandardOutput.ReadToEndAsync();
            var stderr = p.StandardError.ReadToEndAsync();
            if (stdin is not null) p.StandardInput.Write(stdin);
            p.StandardInput.Close();
            if (!p.WaitForExit((int)timeout.TotalMilliseconds))
            {
                try { p.Kill(entireProcessTree: true); } catch { /* gone */ }
                return null;
            }
            return p.ExitCode == 0 ? stdout.GetAwaiter().GetResult() : null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return null; // the tool is not installed
        }
    }

    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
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

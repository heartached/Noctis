using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Threading.Tasks;
using Avalonia.Controls;
using Noctis.Helpers;

namespace Noctis.Services;

/// <summary>
/// Windows: keeps BOTH pinned/Start-Menu/Desktop shortcuts AND unpinned running windows
/// synced to the chosen App Icon. Shortcuts point at the copied .ico and trigger
/// SHChangeNotify so Explorer drops stale cached icons; running HWNDs receive WM_SETICON
/// (ICON_BIG + ICON_SMALL from LoadImageW) and PKEY_AppUserModel_RelaunchIconResource so
/// unpinned taskbar buttons never fall back to the baked-in Classic .exe resource.
/// </summary>
public static class PinnedShortcutIcon
{
    private static readonly object s_gate = new();
    private static readonly object s_iconGate = new();
    private static readonly Dictionary<IntPtr, (IntPtr Big, IntPtr Small)> s_windowIcons = new();

    internal static string PinnedFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "Microsoft", "Internet Explorer", "Quick Launch", "User Pinned", "TaskBar");

    internal static IEnumerable<(string Folder, bool Recursive)> ShortcutFolders()
    {
        yield return (PinnedFolder, false);
        yield return (Environment.GetFolderPath(Environment.SpecialFolder.Programs), true);
        yield return (Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), true);
        yield return (Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), false);
        yield return (Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory), false);
    }

    /// <summary>Where the chosen icon is copied so the shortcut can point at a real file.</summary>
    internal static string IconFile(string id) => Path.Combine(AppPaths.DataRoot, "app-icons", id + ".ico");

    /// <summary>Normalises a shortcut target or icon path for case-insensitive comparison.</summary>
    private static string? NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            var expanded = Environment.ExpandEnvironmentVariables(path.Trim().Trim('"'));
            if (expanded.Length == 0) return null;
            return Path.GetFullPath(expanded).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>True when a shortcut target is this exe (case-insensitive, normalised paths).</summary>
    internal static bool IsSameExe(string? target, string? exe)
    {
        var normTarget = NormalizePath(target);
        var normExe = NormalizePath(exe);
        return normTarget != null && normExe != null
            && string.Equals(normTarget, normExe, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Icon location the shortcut should carry: empty = the exe's own (classic) icon.</summary>
    internal static string DesiredIconPath(string id) =>
        id == AppIconService.DefaultId ? "" : IconFile(id);

    /// <summary>Formats a Windows shell icon resource string (<c>path,index</c>), or empty for default.</summary>
    internal static string FormatIconResource(string? iconPath, int iconIndex = 0)
    {
        if (string.IsNullOrWhiteSpace(iconPath)) return "";
        return $"{iconPath.Trim().Trim('"')},{iconIndex}";
    }

    /// <summary>True when a shortcut's current icon location or index differs from the desired one.</summary>
    internal static bool ShouldUpdateShortcut(string? currentPath, int currentIconIndex, string desiredPath)
    {
        var cur = NormalizePath(currentPath) ?? "";
        var des = NormalizePath(desiredPath) ?? "";
        if (!string.Equals(cur, des, StringComparison.OrdinalIgnoreCase)) return true;
        return des.Length > 0 && currentIconIndex != 0;
    }

    /// <summary>
    /// True when Explorer should be notified to refresh cached icons: either a shortcut
    /// changed, the .ico bytes changed on disk, or the caller forced a refresh (e.g. an
    /// explicit icon switch when Explorer may still hold a stale cached icon).
    /// </summary>
    internal static bool ShouldNotifyShell(bool anyUpdated, bool iconFileChanged, bool forceNotify) =>
        anyUpdated || iconFileChanged || forceNotify;

    /// <summary>Writes the chosen .ico to disk for non-classic icons. Returns its path and whether it changed.</summary>
    internal static (string Path, bool Changed) EnsureIconFile(string id, byte[]? icoBytes)
    {
        var desired = DesiredIconPath(id);
        if (desired.Length == 0 || icoBytes == null) return ("", false);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(desired)!);
            if (File.Exists(desired) && new FileInfo(desired).Length == icoBytes.Length)
                return (desired, false);
            File.WriteAllBytes(desired, icoBytes);
            return (desired, true);
        }
        catch (Exception ex)
        {
            DebugLogger.Error(DebugLogger.Category.UI, "AppIcon.File", $"{id}: {ex.Message}");
            return ("", false);
        }
    }

    /// <summary>
    /// Applies the chosen icon directly to the native Win32 HWND (<c>WM_SETICON</c> big+small
    /// and <c>PKEY_AppUserModel_RelaunchIconResource</c>) so unpinned taskbar buttons follow
    /// live icon switches instead of falling back to the embedded Classic .exe icon.
    /// </summary>
    internal static void ApplyWindowIcon(Window window, string id, string? iconPath)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            if (window.TryGetPlatformHandle() is not { HandleDescriptor: "HWND" } handle || handle.Handle == IntPtr.Zero)
                return;
            var hwnd = handle.Handle;
            var isClassic = id == AppIconService.DefaultId || string.IsNullOrWhiteSpace(iconPath) || !File.Exists(iconPath);

            IntPtr newBig = IntPtr.Zero;
            IntPtr newSmall = IntPtr.Zero;
            if (!isClassic)
            {
                var cxBig = GetSystemMetrics(SM_CXICON);
                var cyBig = GetSystemMetrics(SM_CYICON);
                var cxSmall = GetSystemMetrics(SM_CXSMICON);
                var cySmall = GetSystemMetrics(SM_CYSMICON);
                newBig = LoadImageW(IntPtr.Zero, iconPath!, IMAGE_ICON, cxBig, cyBig, LR_LOADFROMFILE);
                newSmall = LoadImageW(IntPtr.Zero, iconPath!, IMAGE_ICON, cxSmall, cySmall, LR_LOADFROMFILE);
            }

            // Replace HWND icons before destroying any previously allocated handles.
            (IntPtr Big, IntPtr Small) previous = default;
            lock (s_iconGate)
            {
                s_windowIcons.TryGetValue(hwnd, out previous);
                if (newBig != IntPtr.Zero || newSmall != IntPtr.Zero)
                    s_windowIcons[hwnd] = (newBig, newSmall);
                else
                    s_windowIcons.Remove(hwnd);
            }

            if (isClassic || newBig != IntPtr.Zero)
                SendMessageW(hwnd, WM_SETICON, new IntPtr(ICON_BIG), newBig);
            if (isClassic || newSmall != IntPtr.Zero)
                SendMessageW(hwnd, WM_SETICON, new IntPtr(ICON_SMALL), newSmall);

            if (previous.Big != IntPtr.Zero && previous.Big != newBig) DestroyIcon(previous.Big);
            if (previous.Small != IntPtr.Zero && previous.Small != newSmall) DestroyIcon(previous.Small);

            SetWindowRelaunchIcon(hwnd, isClassic ? null : FormatIconResource(iconPath, 0));
        }
        catch (Exception ex)
        {
            DebugLogger.Error(DebugLogger.Category.UI, "AppIcon.Hwnd", ex.Message);
        }
    }

    /// <summary>Frees any native HICON handles allocated for <paramref name="window"/>.</summary>
    internal static void ReleaseWindowIcon(Window window)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            if (window.TryGetPlatformHandle() is not { HandleDescriptor: "HWND" } handle || handle.Handle == IntPtr.Zero)
                return;
            (IntPtr Big, IntPtr Small) previous;
            lock (s_iconGate)
            {
                if (!s_windowIcons.Remove(handle.Handle, out previous)) return;
            }
            if (previous.Big != IntPtr.Zero) DestroyIcon(previous.Big);
            if (previous.Small != IntPtr.Zero) DestroyIcon(previous.Small);
        }
        catch (Exception ex)
        {
            DebugLogger.Error(DebugLogger.Category.UI, "AppIcon.HwndRelease", ex.Message);
        }
    }

    private static void SetWindowRelaunchIcon(IntPtr hwnd, string? iconResource)
    {
        IPropertyStore? store = null;
        var pv = default(PropVariant);
        try
        {
            var iid = IID_IPropertyStore;
            if (SHGetPropertyStoreForWindow(hwnd, ref iid, out store) != 0 || store == null) return;
            var key = PKEY_AppUserModel_RelaunchIconResource;
            if (string.IsNullOrEmpty(iconResource))
            {
                pv.vt = VT_EMPTY;
            }
            else
            {
                pv.vt = VT_LPWSTR;
                pv.ptr1 = Marshal.StringToCoTaskMemUni(iconResource);
            }
            store.SetValue(ref key, ref pv);
            store.Commit();
        }
        catch (Exception ex)
        {
            DebugLogger.Warn(DebugLogger.Category.UI, "AppIcon.PropertyStore", ex.Message);
        }
        finally
        {
            if (pv.vt == VT_LPWSTR && pv.ptr1 != IntPtr.Zero)
                PropVariantClear(ref pv);
            if (store != null)
                Marshal.ReleaseComObject(store);
        }
    }

    /// <summary>
    /// Fire and forget, off the UI thread. <paramref name="icoBytes"/> is the chosen icon
    /// (read from avares on the UI side); null for classic.
    /// </summary>
    public static void Sync(string id, byte[]? icoBytes, bool forceNotify = false)
    {
        if (!OperatingSystem.IsWindows()) return;
        var exe = Environment.ProcessPath;
        _ = Task.Run(() =>
        {
            lock (s_gate)
            {
                try { SyncCore(id, icoBytes, exe, forceNotify); }
                catch (Exception ex)
                {
                    DebugLogger.Error(DebugLogger.Category.UI, "AppIcon.Pinned", ex.Message);
                }
            }
        });
    }

    /// <summary>
    /// Settings › Reset Everything: deletes the icon copies once the classic icon is back (the
    /// reset's AppIcon change queued that <see cref="Sync"/> first; the same gate keeps them in
    /// order). A pinned shortcut of another Noctis on this data folder that still points here
    /// gets its copy rewritten by that app's next start (it syncs at launch).
    /// </summary>
    public static Task ClearIconCopiesAsync(string dataRoot) => Task.Run(() =>
    {
        lock (s_gate)
        {
            var dir = Path.Combine(dataRoot, "app-icons");
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    });

    private static IEnumerable<string> EnumerateShortcuts(string folder, bool recursive)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) yield break;
        var pending = new Stack<string>();
        pending.Push(folder);
        while (pending.Count > 0)
        {
            var dir = pending.Pop();
            string[] files;
            try { files = Directory.GetFiles(dir, "*.lnk"); }
            catch { continue; }
            foreach (var f in files) yield return f;
            if (!recursive) continue;
            string[] subdirs;
            try { subdirs = Directory.GetDirectories(dir); }
            catch { continue; }
            foreach (var sub in subdirs) pending.Push(sub);
        }
    }

    private static void SyncCore(string id, byte[]? icoBytes, string? exe, bool forceNotify)
    {
        if (exe == null) return;
        var desired = DesiredIconPath(id);
        var iconFileChanged = false;
        if (desired.Length > 0)
        {
            if (icoBytes == null) return;
            var (writtenPath, changed) = EnsureIconFile(id, icoBytes);
            if (writtenPath.Length == 0) return;
            desired = writtenPath;
            iconFileChanged = changed;
        }

        var matched = new List<string>();
        var anyUpdated = false;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (folder, recursive) in ShortcutFolders())
        {
            foreach (var lnk in EnumerateShortcuts(folder, recursive))
            {
                if (!seen.Add(lnk)) continue;
                IShellLinkW? link = null;
                try
                {
                    link = (IShellLinkW)new ShellLink();
                    var file = (IPersistFile)link;
                    file.Load(lnk, 0);
                    var target = new StringBuilder(1024);
                    link.GetPath(target, target.Capacity, IntPtr.Zero, 0);
                    if (!IsSameExe(target.ToString(), exe)) continue;

                    matched.Add(lnk);
                    var current = new StringBuilder(1024);
                    link.GetIconLocation(current, current.Capacity, out var currentIndex);
                    if (!ShouldUpdateShortcut(current.ToString(), currentIndex, desired)) continue;

                    link.SetIconLocation(desired, 0);
                    file.Save(lnk, true);
                    anyUpdated = true;
                    DebugLogger.Info(DebugLogger.Category.UI, "AppIcon.Pinned", $"{Path.GetFileName(lnk)} -> {id}");
                }
                catch (Exception ex)
                {
                    DebugLogger.Warn(DebugLogger.Category.UI, "AppIcon.Pinned", $"{Path.GetFileName(lnk)}: {ex.Message}");
                }
                finally
                {
                    if (link != null) Marshal.ReleaseComObject(link);
                }
            }
        }

        if (matched.Count > 0 && ShouldNotifyShell(anyUpdated, iconFileChanged, forceNotify))
        {
            foreach (var lnk in matched)
                SHChangeNotify(SHCNE_UPDATEITEM, SHCNF_PATHW, lnk, IntPtr.Zero);
            // UPDATEITEM alone often leaves the taskbar button on a stale cached icon.
            // ASSOCCHANGED makes Explorer re-read its icons once for the whole batch.
            SHChangeNotify(SHCNE_ASSOCCHANGED, SHCNF_IDLIST, IntPtr.Zero, IntPtr.Zero);
        }
    }

    private const int SHCNE_UPDATEITEM = 0x00002000;
    private const uint SHCNF_PATHW = 0x0005;
    private const int SHCNE_ASSOCCHANGED = 0x08000000;
    private const uint SHCNF_IDLIST = 0x0000;

    private const uint WM_SETICON = 0x0080;
    private const int ICON_SMALL = 0;
    private const int ICON_BIG = 1;
    private const uint IMAGE_ICON = 1;
    private const uint LR_LOADFROMFILE = 0x00000010;
    private const int SM_CXICON = 11;
    private const int SM_CYICON = 12;
    private const int SM_CXSMICON = 49;
    private const int SM_CYSMICON = 50;
    private const ushort VT_EMPTY = 0;
    private const ushort VT_LPWSTR = 31;

    private static readonly Guid IID_IPropertyStore = new("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99");
    private static readonly PropertyKey PKEY_AppUserModel_RelaunchIconResource =
        new(new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), 3);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern void SHChangeNotify(int eventId, uint flags, string item1, IntPtr item2);

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(int eventId, uint flags, IntPtr item1, IntPtr item2);

    [DllImport("shell32.dll")]
    private static extern int SHGetPropertyStoreForWindow(IntPtr hwnd, ref Guid riid, out IPropertyStore propertyStore);

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropVariant pvar);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadImageW(IntPtr hInst, string name, uint type, int cx, int cy, uint fuLoad);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct PropertyKey
    {
        public Guid fmtid;
        public uint pid;
        public PropertyKey(Guid fmtid, uint pid) { this.fmtid = fmtid; this.pid = pid; }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct PropVariant
    {
        public ushort vt;
        public ushort wReserved1;
        public ushort wReserved2;
        public ushort wReserved3;
        public IntPtr ptr1;
        public IntPtr ptr2;
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint cProps);
        [PreserveSig] int GetAt(uint iProp, out PropertyKey pkey);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant pv);
        [PreserveSig] int SetValue(ref PropertyKey key, ref PropVariant pv);
        [PreserveSig] int Commit();
    }

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink { }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cch, IntPtr pfd, uint fFlags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cch);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cch);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cch);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out short pwHotkey);
        void SetHotkey(short wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cch, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);
        void Resolve(IntPtr hwnd, uint fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }
}

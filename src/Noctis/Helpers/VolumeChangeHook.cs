using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace Noctis.Helpers;

/// <summary>
/// Windows: tells of volumes arriving or leaving (an SD card, a USB drive, media in a card
/// reader, a mapped network drive) through WM_DEVICECHANGE, which Windows sends to every
/// top-level window for volumes without any registration. Hands on the drive roots ("E:\") so
/// the drive check looks at the music folders on them at once (Discord, jfoifs). No disk is
/// touched here.
/// </summary>
public sealed class VolumeChangeHook : IDisposable
{
    private readonly IntPtr _hwnd;
    private readonly SubclassProc _proc;
    private readonly Action<IReadOnlyCollection<string>> _volumesChanged;
    private bool _installed;

    public VolumeChangeHook(IntPtr hwnd, Action<IReadOnlyCollection<string>> volumesChanged)
    {
        _hwnd = hwnd;
        _volumesChanged = volumesChanged;
        _proc = WndProc; // kept alive for as long as the subclass is installed
        if (!OperatingSystem.IsWindows() || hwnd == IntPtr.Zero) return;
        _installed = SetWindowSubclass(hwnd, _proc, (UIntPtr)SubclassId, IntPtr.Zero);
    }

    /// <summary>The drive roots of a DEV_BROADCAST_VOLUME unit mask (bit 0 = A:).</summary>
    public static IReadOnlyCollection<string> DrivesOf(uint unitMask)
    {
        var drives = new List<string>();
        for (var i = 0; i < 26; i++)
            if ((unitMask & (1u << i)) != 0)
                drives.Add($"{(char)('A' + i)}:\\");
        return drives;
    }

    private IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam, UIntPtr id, IntPtr refData)
    {
        if (msg == WmDeviceChange && lParam != IntPtr.Zero)
        {
            var evt = (long)wParam;
            if (evt is DbtDeviceArrival or DbtDeviceRemoveComplete)
            {
                try
                {
                    // DEV_BROADCAST_HDR: size, device type, reserved; DEV_BROADCAST_VOLUME adds the unit mask.
                    if (Marshal.ReadInt32(lParam, 4) == DbtDevtypVolume)
                    {
                        var drives = DrivesOf((uint)Marshal.ReadInt32(lParam, 12));
                        if (drives.Count > 0) _volumesChanged(drives);
                    }
                }
                catch { /* a malformed broadcast is ignored; the slow check still runs */ }
            }
        }
        return DefSubclassProc(hwnd, msg, wParam, lParam);
    }

    public void Dispose()
    {
        if (!_installed) return;
        _installed = false;
        RemoveWindowSubclass(_hwnd, _proc, (UIntPtr)SubclassId);
    }

    private const uint WmDeviceChange = 0x0219;
    private const long DbtDeviceArrival = 0x8000, DbtDeviceRemoveComplete = 0x8004;
    private const int DbtDevtypVolume = 2;
    private const uint SubclassId = 0x4E56; // "NV"

    private delegate IntPtr SubclassProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, UIntPtr id, IntPtr refData);

    [DllImport("comctl32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowSubclass(IntPtr hWnd, SubclassProc proc, UIntPtr id, IntPtr refData);
    [DllImport("comctl32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveWindowSubclass(IntPtr hWnd, SubclassProc proc, UIntPtr id);
    [DllImport("comctl32.dll")]
    private static extern IntPtr DefSubclassProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
}

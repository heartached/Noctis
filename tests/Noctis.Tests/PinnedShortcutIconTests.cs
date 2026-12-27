using System;
using System.IO;
using System.Runtime.InteropServices;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// App Icon on a pinned taskbar button (11-03): only the pinned shortcut of THIS exe is
/// repointed; classic resets it to the exe's own icon.
/// </summary>
public class PinnedShortcutIconTests
{
    [Theory]
    [InlineData(@"G:\Noctis\Noctis.exe", @"G:\Noctis\Noctis.exe", true)]
    [InlineData(@"g:\noctis\NOCTIS.EXE", @"G:\Noctis\Noctis.exe", true)]
    [InlineData(@"G:\Noctis\.\Noctis.exe", @"G:\Noctis\Noctis.exe", true)]
    [InlineData(" \"G:/Noctis/Noctis.exe\" ", @"G:\Noctis\Noctis.exe", true)]
    [InlineData(@"C:\dev\bin\Debug\Noctis.exe", @"G:\Noctis\Noctis.exe", false)]
    [InlineData("", @"G:\Noctis\Noctis.exe", false)]
    [InlineData(null, @"G:\Noctis\Noctis.exe", false)]
    public void Only_this_exe_matches(string? target, string exe, bool expected) =>
        Assert.Equal(expected, PinnedShortcutIcon.IsSameExe(target, exe));

    [Fact]
    public void Classic_resets_to_exe_icon_others_point_at_copied_ico()
    {
        Assert.Equal("", PinnedShortcutIcon.DesiredIconPath(AppIconService.DefaultId));
        var dark = PinnedShortcutIcon.DesiredIconPath("dark");
        Assert.Equal("dark.ico", Path.GetFileName(dark));
        Assert.Equal("app-icons", Path.GetFileName(Path.GetDirectoryName(dark)));
    }

    [Theory]
    [InlineData(@"G:\data\app-icons\dark.ico", 0, @"G:\data\app-icons\dark.ico", false)]
    [InlineData(@"g:/data/app-icons/DARK.ICO", 0, @"G:\data\app-icons\dark.ico", false)]
    [InlineData(@"G:\data\app-icons\dark.ico", 1, @"G:\data\app-icons\dark.ico", true)]
    [InlineData(@"G:\data\app-icons\classic.ico", 0, @"G:\data\app-icons\dark.ico", true)]
    [InlineData("", 0, "", false)]
    [InlineData(@"G:\data\app-icons\dark.ico", 0, "", true)]
    public void Shortcut_update_and_notify_decisions(string current, int currentIndex, string desired, bool expectedUpdate)
    {
        Assert.Equal(expectedUpdate, PinnedShortcutIcon.ShouldUpdateShortcut(current, currentIndex, desired));
        Assert.False(PinnedShortcutIcon.ShouldNotifyShell(false, false, false));
        Assert.True(PinnedShortcutIcon.ShouldNotifyShell(true, false, false));
        Assert.True(PinnedShortcutIcon.ShouldNotifyShell(false, true, false));
        Assert.True(PinnedShortcutIcon.ShouldNotifyShell(false, false, true));
    }

    [Theory]
    [InlineData(null, 0, "")]
    [InlineData("   ", 0, "")]
    [InlineData(@"C:\Noctis\app-icons\ruby.ico", 0, @"C:\Noctis\app-icons\ruby.ico,0")]
    [InlineData(" \"C:\\Noctis\\Noctis.exe\" ", 0, @"C:\Noctis\Noctis.exe,0")]
    public void Formats_icon_resource_for_window_property_store(string? path, int index, string expected) =>
        Assert.Equal(expected, PinnedShortcutIcon.FormatIconResource(path, index));

    [Fact]
    public void PropVariant_matches_native_size() =>
        Assert.Equal(IntPtr.Size == 8 ? 24 : 16, Marshal.SizeOf<PinnedShortcutIcon.PropVariant>());
}

using System;
using System.Globalization;
using System.Runtime.InteropServices;
using Avalonia.Input;
using MacExplorer.Platforms.Abstractions;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Tests;
using Xunit;

namespace MacExplorer.UnitTests;

[Trait("Kind", "Unit")]
[Trait("Area", "Platform")]
public sealed class PlatformAbstractionsTests
{
    [Fact]
    public void PlatformPathPreservesRootAndNormalizesChildPaths()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(@"C:\", PlatformPath.Normalize(@"C:\"));
            Assert.Equal(@"C:\Users\Demo", PlatformPath.Normalize(@"C:\Users\Demo\"));
            Assert.True(PlatformPath.IsDriveOrRootPath(@"C:\"));
            Assert.False(PlatformPath.IsDriveOrRootPath(@"C:\Users"));
            Assert.True(PlatformPath.IsSameOrChild(@"c:\users\demo\file.txt", @"C:\Users\Demo"));
            Assert.True(PlatformPath.IsSameOrChild(@"C:\Users\Demo\..hidden\file.txt", @"C:\Users\Demo"));
            Assert.True(PlatformPath.IsSameOrChild(@"C:\Users\Demo", @"C:\"));
            Assert.False(PlatformPath.IsSameOrChild(@"C:\Users\Demo2\file.txt", @"C:\Users\Demo"));
            Assert.False(PlatformPath.IsSameOrChild(@"D:\Users\Demo\file.txt", @"C:\Users\Demo"));
            Assert.Equal(@"C:\", PlatformPath.GetParentPath(@"C:\Users"));
            Assert.Equal(string.Empty, PlatformPath.GetParentPath(@"C:\"));
        }
        else
        {
            Assert.Equal("/", PlatformPath.Normalize("/"));
            Assert.True(PlatformPath.IsDriveOrRootPath("/"));
            Assert.True(PlatformPath.IsSameOrChild("/tmp/demo/file.txt", "/tmp/demo"));
            Assert.True(PlatformPath.IsSameOrChild("/tmp/demo/..hidden/file.txt", "/tmp/demo"));
            Assert.True(PlatformPath.IsSameOrChild("/tmp/demo", "/"));
            Assert.False(PlatformPath.IsSameOrChild("/tmp/demo2/file.txt", "/tmp/demo"));
            Assert.False(PlatformPath.IsSameOrChild("/", "/tmp/demo"));
        }

        Assert.True(BackgroundTaskManager.IsSameOrChildPath("__remote:s1:/a/b", "__remote:s1:/a"));
        Assert.True(BackgroundTaskManager.IsSameOrChildPath("__remote:s1:/a", "__remote:s1:/"));
        Assert.False(BackgroundTaskManager.IsSameOrChildPath("__remote:s1:/ab", "__remote:s1:/a"));
        Assert.False(BackgroundTaskManager.IsSameOrChildPath("__remote:s2:/a/b", "__remote:s1:/a"));
    }

    [Fact]
    public void BrandingAndShortcutsMatchCurrentPlatform()
    {
        using var service = new ShortcutService(new InMemorySettingsService());
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal("MExplorer", AppBranding.GetName(CultureInfo.GetCultureInfo("zh-CN")));
            Assert.Equal(KeyModifiers.Control, PlatformShortcuts.PrimaryModifier);
            Assert.Equal("Ctrl+Shift+F", PlatformShortcuts.FormatModifiersAndKey(KeyModifiers.Control | KeyModifiers.Shift, Key.F));
            Assert.Equal("Del", PlatformShortcuts.FormatModifiersAndKey(KeyModifiers.None, Key.Delete));

            Assert.Equal("Ctrl+F", service.GetDisplay(ShortcutIds.PageSearch));
            Assert.Equal("F11", service.GetDisplay(ShortcutIds.FullScreen));
            Assert.Equal("F2", service.GetDisplay("fixed.rename"));
            Assert.True(service.TrySet(ShortcutIds.PageSearch, new ShortcutBinding(Key.J, KeyModifiers.Control), out var error), error);
            Assert.Equal("Ctrl+J", service.GetDisplay(ShortcutIds.PageSearch));
            Assert.True(service.TrySet(ShortcutIds.PageSearch, new ShortcutBinding(Key.J, KeyModifiers.None), out error), error);
            Assert.Equal("J", service.GetDisplay(ShortcutIds.PageSearch));
        }
        else if (OperatingSystem.IsMacOS())
        {
            Assert.Equal(KeyModifiers.Meta, PlatformShortcuts.PrimaryModifier);
            Assert.Equal("⇧⌘F", PlatformShortcuts.FormatModifiersAndKey(KeyModifiers.Meta | KeyModifiers.Shift, Key.F));
            Assert.Equal("⌘F", service.GetDisplay(ShortcutIds.PageSearch));
        }

        var winArm = AppUpdateService.ResolveDownloadUri("https://example.com/MExplorer-2.1.0-win-x64-setup.exe", "2.1.0", Architecture.Arm64);
        Assert.Equal("https://example.com/MExplorer-2.1.0-win-arm64-setup.exe", winArm.AbsoluteUri);
        var winX64 = AppUpdateService.ResolveDownloadUri("https://example.com/MExplorer-2.1.0-win-arm64-portable.zip", "2.1.0", Architecture.X64);
        Assert.Equal("https://example.com/MExplorer-2.1.0-win-x64-portable.zip", winX64.AbsoluteUri);
    }
}

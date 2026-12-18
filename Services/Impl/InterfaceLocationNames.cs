using System;
using System.IO;
using MacExplorer.Platforms.Abstractions;

namespace MacExplorer.Services.Impl;

internal static class InterfaceLocationNames
{
    public static string? Get(string path, string home)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        var normalized = PlatformPath.Normalize(path);
        var cmp = PlatformPath.Comparison;
        string? name;
        if (!OperatingSystem.IsWindows() && string.Equals(normalized, "/Applications", cmp))
            name = "应用程序";
        else if (!OperatingSystem.IsWindows() && string.Equals(normalized, "/Users", cmp))
            name = "用户";
        else if (string.Equals(normalized, PlatformPath.GetUserFolder(home, "Desktop"), cmp))
            name = "桌面";
        else if (string.Equals(normalized, PlatformPath.GetUserFolder(home, "Documents"), cmp))
            name = "文稿";
        else if (string.Equals(normalized, PlatformPath.GetUserFolder(home, "Downloads"), cmp))
            name = "下载";
        else if (string.Equals(normalized, PlatformPath.GetUserFolder(home, "Pictures"), cmp))
            name = "图片";
        else if (string.Equals(normalized, PlatformPath.GetUserFolder(home, "Music"), cmp))
            name = "音乐";
        else if (string.Equals(normalized, PlatformPath.Normalize(Path.Combine(home, ".Trash")), cmp))
            name = OperatingSystem.IsWindows() ? "回收站" : "废纸篓";
        else
            name = null;

        return name == null ? null : LocalizationText.Get(name);
    }
}

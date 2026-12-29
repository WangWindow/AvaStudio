namespace AvaStudio.Models;

/// <summary>Windows 路径不区分大小写。在 Linux 上 foo.flac 和 Foo.flac 可以是两个文件。</summary>
internal static class MediaPath
{
    public static StringComparer Comparer { get; } = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;
}

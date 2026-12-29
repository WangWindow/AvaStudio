using AvaStudio.Models;

namespace AvaStudio.Services.Library;

internal static class LocalMediaFiles
{
    /// <summary>文件选择、拖放和命令行共享相同的过滤规则，保留输入顺序并跳过目录链接。</summary>
    public static string[] Expand(IEnumerable<string> paths, CancellationToken token)
    {
        var files = new List<string>();
        var seen = new HashSet<string>(MediaPath.Comparer);
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System,
        };

        void Add(string path)
        {
            if (MediaFileTypes.IsSupported(path) && seen.Add(path))
            {
                files.Add(path);
            }
        }

        foreach (var input in paths)
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(input))
            {
                continue;
            }

            try
            {
                var path = Path.GetFullPath(input);
                if (Directory.Exists(path))
                {
                    var index = files.Count;
                    foreach (var file in Directory.EnumerateFiles(path, "*", options))
                    {
                        token.ThrowIfCancellationRequested();
                        Add(file);
                    }

                    files.Sort(index, files.Count - index, StringComparer.CurrentCultureIgnoreCase);
                }
                else if (File.Exists(path))
                {
                    Add(path);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
            {
                // 继续处理同一批次其他可访问的路径。
            }
        }

        return files.ToArray();
    }
}

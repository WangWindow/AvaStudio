namespace AvaStudio.Helpers;

/// <summary>先在目标目录完整写入，再原子替换。多实例和并行扫描不会共用同一临时文件。</summary>
internal static class AtomicFile
{
    public static void Write(string path, Action<Stream> write, bool overwrite = true)
    {
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                write(stream);
            }

            File.Move(temporary, path, overwrite);
        }
        catch
        {
            try
            {
                File.Delete(temporary);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // 保留原始写入错误。
            }

            throw;
        }
    }
}

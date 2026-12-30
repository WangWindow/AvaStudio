namespace AvaStudio.Platform;

/// <summary>只在显式请求诊断时记录渲染路径，不写入播放文件名。</summary>
internal static class VideoDiagnostics
{
    private static readonly Lock Gate = new();
    internal static bool Enabled { get; } = Environment.GetEnvironmentVariable("AVASTUDIO_VIDEO_LOG") == "1";

    public static void Write(string message)
    {
        if (!Enabled)
        {
            return;
        }

        try
        {
            var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AvaStudio", "logs");
            Directory.CreateDirectory(directory);
            lock (Gate)
            {
                File.AppendAllText(Path.Combine(directory, "video.log"), $"[{DateTimeOffset.Now:O}] {message}\n");
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // 写日志失败不能影响播放。
        }
    }
}

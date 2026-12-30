using AwAUI;
using AwAUI.UI;

namespace AvaStudio.Platform;

/// <summary>先关闭播放会话并释放 mpv 渲染上下文，最后释放窗口持有的输出。</summary>
public interface IVideoOutput : IDisposable
{
    Node Surface { get; }
    bool UsesNativeSurface => false;
    void SetDisplaySize(PixelSize size) { }
    void ReleaseFrame() { }
    void Hide() => ReleaseFrame();
}

public interface IMpvRenderVideoOutput : IVideoOutput
{
    bool Accelerated => false;
    bool HighQuality => Accelerated;
    void AttachMpvContext(IntPtr mpvContext);
    Task<bool> ReleaseMpvContextAsync(CancellationToken cancellationToken = default);
}

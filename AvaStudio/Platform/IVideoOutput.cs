using AwAUI.UI;

namespace AvaStudio.Platform;

/// <summary>AwAUI 视频表面。释放顺序为播放会话、mpv 渲染上下文、原生窗口。</summary>
public interface IVideoOutput : IDisposable
{
    Node Surface { get; }
    bool UsesNativeSurface => this is INativeVideoOutput;
    void ReleaseFrame() { }
    void Hide() => ReleaseFrame();
}

/// <summary>已创建的原生窗口句柄，交给 libmpv 的 wid 选项。</summary>
public interface INativeVideoOutput : IVideoOutput
{
    long WindowId { get; }
    bool HighQuality { get; }
}

public interface IMpvRenderVideoOutput : IVideoOutput
{
    bool Accelerated => false;
    void AttachMpvContext(IntPtr mpvContext);
    Task<bool> ReleaseMpvContextAsync(CancellationToken cancellationToken = default);
}

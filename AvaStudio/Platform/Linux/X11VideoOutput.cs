#if LINUX
using System.Runtime.InteropServices;
using AwAUI.Platform;
using AwAUI.UI;

namespace AvaStudio.Platform.Linux;

/// <summary>
/// 发布包的 libmpv 支持渲染 API，但未编译 X11 视频驱动。由 AwAUI 管理子窗口的位置和
/// DPI，GLX 工作线程直接往该窗口的默认帧缓冲绘制。创建失败时仍可在同一 mpv 会话中播放。
/// </summary>
internal sealed partial class X11VideoOutput(
    IntPtr display, nuint window, Action<Action> post, Action outputChanged) : IMpvRenderVideoOutput
{
    private nuint _window = window;
    private volatile GlxRenderer? _renderer;
    private volatile CompositedVideoOutput? _fallback;

    public bool UsesNativeSurface => _fallback is null;
    public bool Accelerated => _fallback is null;

    public Node Surface => _fallback?.Surface ?? new NativeViewHost(new NativeViewHandle((IntPtr)_window, "XID"))
    {
        Class = "video-output",
    };

    public static X11VideoOutput? TryCreate(PlatformHandle parent, Action<Action> post, Action outputChanged)
    {
        if (parent.DisplayHandle == IntPtr.Zero)
        {
            return null;
        }

        var child = XCreateSimpleWindow(parent.DisplayHandle, (nuint)parent.Handle, 0, 0, 1, 1, 0, 0, 0);
        if (child == 0)
        {
            return null;
        }

        XSync(parent.DisplayHandle, 0);
        return new X11VideoOutput(parent.DisplayHandle, child, post, outputChanged);
    }

    public void AttachMpvContext(IntPtr mpvContext)
    {
        if (_fallback is null)
        {
            try
            {
                _renderer = GlxRenderer.Start(display, _window, mpvContext);
                return;
            }
            catch (Exception e) when (e is InvalidOperationException or DllNotFoundException or EntryPointNotFoundException)
            {
                System.Diagnostics.Debug.WriteLine($"[GLX] {e.Message}");
                _fallback = new CompositedVideoOutput(post);
                post(outputChanged);
            }
        }

        _fallback.AttachMpvContext(mpvContext);
    }

    public async Task<bool> ReleaseMpvContextAsync(CancellationToken cancellationToken = default)
    {
        if (_fallback is { } software)
        {
            return await software.ReleaseMpvContextAsync(cancellationToken).ConfigureAwait(false);
        }

        if (Interlocked.Exchange(ref _renderer, null) is { } renderer)
        {
            await renderer.StopAsync().ConfigureAwait(false);
        }

        return true;
    }

    public void SetDisplaySize(AwAUI.PixelSize size) => _fallback?.SetDisplaySize(size);
    public void Hide() => _fallback?.Hide();
    public void ReleaseFrame() => _fallback?.ReleaseFrame();

    public void Dispose()
    {
        _fallback?.Dispose();
        if (_window != 0)
        {
            XDestroyWindow(display, _window);
            _window = 0;
        }
    }

    [LibraryImport("libX11.so.6")]
    private static partial nuint XCreateSimpleWindow(IntPtr display, nuint parent, int x, int y,
        uint width, uint height, uint borderWidth, nuint border, nuint background);

    [LibraryImport("libX11.so.6")]
    private static partial int XDestroyWindow(IntPtr display, nuint window);

    [LibraryImport("libX11.so.6")]
    private static partial int XSync(IntPtr display, int discard);
}
#endif

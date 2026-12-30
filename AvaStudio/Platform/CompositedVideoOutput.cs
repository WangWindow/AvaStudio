using System.Diagnostics;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Graphics.Interop;
using AwAUI.UI;
using AvaStudio.Playback.Mpv;

namespace AvaStudio.Platform;

internal interface IVideoDevice : IDisposable
{
    IntPtr Handle { get; }
    IVideoFrame CreateFrame(PixelSize size);
}

internal interface IVideoFrame : IDisposable
{
    PixelSize Size { get; }
    bool Render(MpvRenderContext renderer, bool redraw);
    void Present(GpuSurface surface);
}

internal sealed class BitmapFrame(PixelSize size) : IVideoFrame
{
    private readonly Bitmap _bitmap = new(size, PixelFormat.Bgra8888);
    public PixelSize Size => _bitmap.Size;

    public bool Render(MpvRenderContext renderer, bool redraw)
    {
        if (!renderer.Render(_bitmap.Address, Size.Width, Size.Height, _bitmap.RowBytes, redraw))
        {
            return false;
        }

        VideoBitmap.MakeOpaque(_bitmap);
        return true;
    }

    public void Present(GpuSurface surface) => surface.PresentSoftwareFallback(_bitmap);
    public void Dispose() => _bitmap.Dispose();
}

/// <summary>
/// 后台只写备用帧，UI 提交后交换前后缓冲。只保留一个待绘制请求，避免队列积压。
/// 共享纹理与软件位图使用相同的 AwAUI 视口，播放控件可覆盖在视频上。
/// </summary>
internal sealed class CompositedVideoOutput(
    Action<Action> post,
    Func<IVideoDevice>? createDevice = null,
    bool highQuality = false,
    Action? recover = null) : IMpvRenderVideoOutput
{
    // 一次性发布设备与上下文。切换页面可能与后台初始化并行，UI 不应释放一个
    // 正在传给 mpv_render_context_create 的 ID3D11Device。
    private sealed record RenderSession(MpvRenderContext Renderer, IVideoDevice? Device) : IDisposable
    {
        public void Dispose()
        {
            Renderer.Dispose();
            Device?.Dispose();
        }
    }

    private readonly GpuSurface _surface = new();
    private RenderSession? _session;
    private IVideoFrame? _front;
    private IVideoFrame? _spare;
    private PixelSize _viewport;
    private PixelSize _video;
    private int _requested;
    private int _scheduled;
    private int _generation;
    private bool _redraw;
    private bool _disposed;
    private int _failed;

    public bool Accelerated => createDevice is not null && Volatile.Read(ref _failed) == 0;
    public bool HighQuality => Accelerated && highQuality;

    public Node Surface => new GpuViewport
    {
        Class = "video-output",
        Style = "object-fit:contain;",
        Surface = _surface,
        OnInteropReady = args => Resize(args.PixelSize),
        OnViewportResize = Resize,
        OnResourcesInvalidated = ReleaseAndRedraw,
        OnContextLost = () => FailDevice("AwAUI device lost"),
    };

    // 在加载文件前的初始化线程调用。硬件初始化失败时使用新的 mpv 实例和软件选项。
    public void AttachMpvContext(IntPtr mpvContext)
    {
        var device = Accelerated ? createDevice!() : null;
        MpvRenderContext? renderer = null;
        try
        {
            renderer = new MpvRenderContext(mpvContext, device?.Handle ?? IntPtr.Zero);
            var session = new RenderSession(renderer, device);
            Interlocked.Exchange(ref _session, session)?.Dispose();
            renderer.Start(RequestFrame);
        }
        catch
        {
            Interlocked.Exchange(ref _session, null);
            renderer?.Dispose();
            device?.Dispose();
            throw;
        }
    }

    public Task<bool> ReleaseMpvContextAsync(CancellationToken cancellationToken = default)
    {
        Interlocked.Exchange(ref _session, null)?.Dispose();
        return Task.FromResult(true);
    }

    public void SetDisplaySize(PixelSize size)
    {
        var session = Volatile.Read(ref _session);
        post(() =>
        {
            if (!_disposed && ReferenceEquals(session, _session) && size != _video)
            {
                _video = size;
                Resize(_viewport);
            }
        });
    }

    private void Resize(PixelSize size)
    {
        _viewport = size;
        _redraw = true;
        RequestFrame();
    }

    // dwidth/dheight 已经考虑了片源的像素宽高比。无需在 CPU 上把小视频放大成
    // 4K 窗口的尺寸，也无需每帧转换和上传信箱黑边。最终等比缩放交给 AwAUI。
    internal static PixelSize TargetSize(PixelSize viewport, PixelSize video, bool accelerated, bool highQuality)
    {
        // 等待 VIDEO_RECONFIG 提供有效尺寸，避免先分配整窗空帧并编译无用的缩放着色器。
        if (viewport.IsEmpty || video.IsEmpty)
        {
            return default;
        }

        var scale = Math.Min((double)viewport.Width / video.Width, (double)viewport.Height / video.Height);
        if (!accelerated)
        {
            scale = Math.Min(scale, Math.Min(2560d / video.Width, 1440d / video.Height));
        }

        // 高画质路径最多放大到每边四倍（540p → 2160p）。更大倍率交给合成器，
        // 避免在拖动窗口时为低分辨率视频反复分配整窗纹理。
        scale = Math.Min(scale, accelerated && highQuality ? 4 : 1);
        return new PixelSize(Math.Max(1, (int)Math.Round(video.Width * scale)),
            Math.Max(1, (int)Math.Round(video.Height * scale)));
    }

    private void RequestFrame()
    {
        Interlocked.Exchange(ref _requested, 1);
        if (Interlocked.Exchange(ref _scheduled, 1) == 0)
        {
            post(RenderNext);
        }
    }

    private async void RenderNext()
    {
        IVideoFrame? frame = null;
        var session = Volatile.Read(ref _session);
        var generation = _generation;
        try
        {
            Interlocked.Exchange(ref _requested, 0);
            if (_disposed || session is null)
            {
                return;
            }

            var size = TargetSize(_viewport, _video, Accelerated, HighQuality);
            if (size.IsEmpty || (!Accelerated && session.Device is not null))
            {
                // 浏览资料库时不做色彩转换，也不阻塞 mpv 的视频时钟。
                session.Renderer.SkipFrame();
                return;
            }

            var redraw = _redraw;
            _redraw = false;
            frame = _spare;
            _spare = null;
            if (frame?.Size != size)
            {
                frame?.Dispose();
                frame = session.Device?.CreateFrame(size) ?? new BitmapFrame(size);
            }

            var success = await Task.Run(() => frame.Render(session.Renderer, redraw)).ConfigureAwait(true);
            if (_disposed || generation != _generation || !ReferenceEquals(session, _session))
            {
                return;
            }

            if (success)
            {
                frame.Present(_surface);
                if (_front?.Size != frame.Size)
                {
                    VideoDiagnostics.Write($"present {(session.Device is null ? "bitmap" : "d3d11")} {size.Width}x{size.Height}");
                }

                _spare = _front;
                _front = frame;
            }
            else
            {
                _spare = frame;
            }

            frame = null;
        }
        catch (Exception exception)
        {
            Debug.WriteLine($"[Video] {exception}");
            if (!_disposed && generation == _generation && ReferenceEquals(session, _session))
            {
                FailDevice(exception.Message);
            }
        }
        finally
        {
            frame?.Dispose();
            Interlocked.Exchange(ref _scheduled, 0);
            if (!_disposed && Volatile.Read(ref _requested) != 0)
            {
                RequestFrame();
            }
        }
    }

    internal bool DisableAcceleration(string reason)
    {
        if (createDevice is null || Interlocked.Exchange(ref _failed, 1) != 0)
        {
            return false;
        }

        VideoDiagnostics.Write($"fallback: {reason}");
        return true;
    }

    private void FailDevice(string reason)
    {
        if (!_disposed && DisableAcceleration(reason))
        {
            ReleaseFrame();
            recover?.Invoke();
        }
    }

    private void ReleaseAndRedraw()
    {
        ReleaseFrame();
        Resize(_viewport);
    }

    public void Hide()
    {
        _viewport = default;
        ReleaseFrame();
    }

    public void ReleaseFrame()
    {
        _generation++;
        _surface.Clear();
        _front?.Dispose();
        _spare?.Dispose();
        _front = _spare = null;
        if (Volatile.Read(ref _session) is null)
        {
            _video = default;
        }
    }

    public void Dispose()
    {
        _disposed = true;
        Interlocked.Exchange(ref _session, null)?.Dispose();
        ReleaseFrame();
        _surface.Dispose();
    }
}

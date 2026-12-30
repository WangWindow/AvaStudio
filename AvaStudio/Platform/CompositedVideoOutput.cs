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
    private readonly GpuSurface _surface = new();
    private MpvRenderContext? _renderer;
    private IVideoDevice? _device;
    private IVideoFrame? _front;
    private IVideoFrame? _spare;
    private PixelSize _viewport;
    private PixelSize _video;
    private int _requested;
    private int _scheduled;
    private int _generation;
    private bool _redraw;
    private bool _disposed;
    private volatile bool _failed;

    public bool Accelerated => createDevice is not null && !_failed;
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
        MpvRenderContext renderer;
        try
        {
            if (Accelerated)
            {
                _device ??= createDevice!();
            }
            renderer = new MpvRenderContext(mpvContext, _device?.Handle ?? IntPtr.Zero);
        }
        catch
        {
            _device?.Dispose();
            _device = null;
            throw;
        }

        Interlocked.Exchange(ref _renderer, renderer)?.Dispose();
        renderer.Start(RequestFrame);
    }

    public Task<bool> ReleaseMpvContextAsync(CancellationToken cancellationToken = default)
    {
        Interlocked.Exchange(ref _renderer, null)?.Dispose();
        return Task.FromResult(true);
    }

    public void SetDisplaySize(PixelSize size)
    {
        var renderer = Volatile.Read(ref _renderer);
        post(() =>
        {
            if (!_disposed && ReferenceEquals(renderer, _renderer) && size != _video)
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
        if (viewport.IsEmpty)
        {
            return default;
        }

        var source = video.IsEmpty ? viewport : video;
        var scale = Math.Min((double)viewport.Width / source.Width, (double)viewport.Height / source.Height);
        if (!accelerated)
        {
            scale = Math.Min(scale, Math.Min(2560d / source.Width, 1440d / source.Height));
        }

        if (!highQuality)
        {
            scale = Math.Min(scale, 1);
        }

        return new PixelSize(Math.Max(1, (int)Math.Round(source.Width * scale)),
            Math.Max(1, (int)Math.Round(source.Height * scale)));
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
        var renderer = Volatile.Read(ref _renderer);
        var generation = _generation;
        try
        {
            Interlocked.Exchange(ref _requested, 0);
            if (_disposed || renderer is null)
            {
                return;
            }

            var size = TargetSize(_viewport, _video, Accelerated, HighQuality);
            if (size.IsEmpty || (_failed && _device is not null))
            {
                // 浏览资料库时不做色彩转换，也不阻塞 mpv 的视频时钟。
                renderer.SkipFrame();
                return;
            }

            var redraw = _redraw;
            _redraw = false;
            frame = _spare;
            _spare = null;
            if (frame?.Size != size)
            {
                frame?.Dispose();
                frame = _device?.CreateFrame(size) ?? new BitmapFrame(size);
            }

            var success = await Task.Run(() => frame.Render(renderer, redraw)).ConfigureAwait(true);
            if (_disposed || generation != _generation || !ReferenceEquals(renderer, _renderer))
            {
                return;
            }

            if (success)
            {
                frame.Present(_surface);
                if (_front?.Size != frame.Size)
                {
                    VideoDiagnostics.Write($"present {(_device is null ? "bitmap" : "d3d11")} {size.Width}x{size.Height}");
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
            if (!_disposed && generation == _generation && ReferenceEquals(renderer, _renderer))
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
        if (!Accelerated)
        {
            return false;
        }

        _failed = true;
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
        if (Volatile.Read(ref _renderer) is null)
        {
            _video = default;
            _device?.Dispose();
            _device = null;
        }
    }

    public void Dispose()
    {
        _disposed = true;
        Interlocked.Exchange(ref _renderer, null)?.Dispose();
        ReleaseFrame();
        _surface.Dispose();
    }
}

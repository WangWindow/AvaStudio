using System.Diagnostics;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Graphics.Interop;
using AwAUI.UI;
using AvaStudio.Playback.Mpv;

namespace AvaStudio.Platform;

/// <summary>
/// mpv 帧通知只投递信号。后台线程写入备用位图，UI 线程提交后交换前后缓冲。
/// 再慢的显示器也只保留一个待绘制请求，不让帧积压到 UI 消息队列里。
/// </summary>
public sealed class SoftwareVideoOutput(Action<Action> post) : IMpvRenderVideoOutput
{
    private readonly GpuSurface _surface = new();
    private MpvSoftwareRenderer? _renderer;
    private Bitmap? _front;
    private Bitmap? _spare;
    private PixelSize _size;
    private int _requested;
    private int _scheduled;
    private int _generation;
    private bool _disposed;

    public Node Surface => new GpuViewport
    {
        Class = "video-output",
        Surface = _surface,
        OnInteropReady = args => Resize(args.PixelSize),
        OnViewportResize = Resize,
    };

    public void AttachMpvContext(IntPtr mpvContext)
    {
        var renderer = new MpvSoftwareRenderer(mpvContext);
        Interlocked.Exchange(ref _renderer, renderer)?.Dispose();
        renderer.Start(RequestFrame);
    }

    public Task<bool> ReleaseMpvContextAsync(CancellationToken cancellationToken = default)
    {
        Interlocked.Exchange(ref _renderer, null)?.Dispose();
        return Task.FromResult(true);
    }

    private void Resize(PixelSize size)
    {
        // 不改变宽高比。软件缩放工作量以 1440p 为上限。
        var factor = Math.Max(1, Math.Max(size.Width / 2560d, size.Height / 1440d));
        _size = new PixelSize((int)(size.Width / factor), (int)(size.Height / factor));
        RequestFrame();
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
        Bitmap? frame = null;
        try
        {
            Interlocked.Exchange(ref _requested, 0);
            var renderer = Volatile.Read(ref _renderer);
            if (_disposed || renderer is null)
            {
                return;
            }

            var size = _size;
            var generation = _generation;
            if (size.Width < 1 || size.Height < 1)
            {
                // 浏览资料库时不做无用的色彩转换，也不阻塞 mpv 的视频时钟。
                renderer.SkipFrame();
                return;
            }

            frame = _spare;
            _spare = null;
            if (frame?.Size != size)
            {
                frame?.Dispose();
                frame = new Bitmap(size, PixelFormat.Bgra8888);
            }

            var success = await Task.Run(() =>
            {
                if (!renderer.Render(frame.Address, size.Width, size.Height, frame.RowBytes))
                {
                    return false;
                }

                VideoBitmap.MakeOpaque(frame);
                return true;
            }).ConfigureAwait(true);

            if (success && !_disposed && generation == _generation && ReferenceEquals(renderer, _renderer))
            {
                _spare = _front;
                _front = frame;
                frame = null;
                _surface.PresentSoftwareFallback(_front);
            }
        }
        catch (Exception exception)
        {
            Debug.WriteLine($"[Video] {exception}");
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

    public void Hide()
    {
        _size = default;
        ReleaseFrame();
    }

    public void ReleaseFrame()
    {
        _generation++;
        _surface.Clear();
        _front?.Dispose();
        _spare?.Dispose();
        _front = _spare = null;
    }

    public void Dispose()
    {
        _disposed = true;
        Interlocked.Exchange(ref _renderer, null)?.Dispose();
        ReleaseFrame();
        _surface.Dispose();
    }
}

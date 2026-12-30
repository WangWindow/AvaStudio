using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace AvaStudio.Playback.Mpv;

/// <summary>libmpv 渲染上下文。渲染和释放互斥，帧通知不能获取该锁。</summary>
internal sealed class MpvRenderContext : IDisposable
{
    private readonly object _gate = new();

    private IntPtr _renderContext;
    private IntPtr _format;
    private GCHandle _self;
    private Action? _frameAvailable;
    private bool _disposed;
    private bool _hasFrame;

    /// <summary>必须在 mpv_initialize 之后、加载文件之前调用。未指定 D3D11 设备时使用软件输出。</summary>
    public MpvRenderContext(IntPtr mpvContext, IntPtr device = default)
    {
        if (mpvContext == IntPtr.Zero)
        {
            throw new ArgumentException("libmpv 上下文不能为空。", nameof(mpvContext));
        }

        var api = device == IntPtr.Zero ? LibMpvRender.ApiTypeSoftware : LibMpvRender.ApiTypeD3D11;
        IntPtr apiType = Marshal.StringToCoTaskMemUTF8(api);
        try
        {
            unsafe
            {
                var parameters = stackalloc MpvRenderParam[3];
                parameters[0] = new MpvRenderParam
                {
                    Type = LibMpvRender.ParamApiType,
                    Data = apiType,
                };
                // render_d3d11.h 中的 mpv_d3d11_init_params 只有一个 ID3D11Device* 字段。
                parameters[1] = device == IntPtr.Zero ? default : new MpvRenderParam
                {
                    Type = LibMpvRender.ParamD3D11InitParams,
                    Data = (IntPtr)(&device),
                };
                parameters[2] = default;

                int error = LibMpvRender.mpv_render_context_create(
                    out _renderContext,
                    mpvContext,
                    (IntPtr)parameters);
                if (error < 0)
                {
                    throw new InvalidOperationException(
                        $"无法创建 libmpv {api} 渲染上下文：{LibMpv.ErrorString(error)}。");
                }
            }
        }
        finally
        {
            Marshal.FreeCoTaskMem(apiType);
        }

        if (device == IntPtr.Zero)
        {
            _format = Marshal.StringToCoTaskMemUTF8(LibMpvRender.SoftwareFormatBgr0);
        }
    }

    /// <summary>注册帧通知：libmpv 的回调线程只负责触发，实际绘制由调用方调度。</summary>
    public void Start(Action frameAvailable)
    {
        ArgumentNullException.ThrowIfNull(frameAvailable);

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_frameAvailable is not null)
            {
                return;
            }

            _frameAvailable = frameAvailable;
            _self = GCHandle.Alloc(this);
            unsafe
            {
                LibMpvRender.mpv_render_context_set_update_callback(
                    _renderContext,
                    (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, void>)&OnFrameAvailable,
                    GCHandle.ToIntPtr(_self));
            }
        }
    }

    /// <summary>把当前视频帧渲染到 32 位 BGRA 缓冲区；失败时保留上一帧。</summary>
    public bool Render(IntPtr buffer, int width, int height, int stride, bool redraw = true)
    {
        if (buffer == IntPtr.Zero || width <= 0 || height <= 0 || stride <= 0)
        {
            return false;
        }

        lock (_gate)
        {
            if (!ShouldDraw(redraw))
            {
                return false;
            }

            unsafe
            {
                var size = stackalloc int[2] { width, height };
                nuint strideValue = (nuint)stride;
                int blockForTargetTime = 0;

                var parameters = stackalloc MpvRenderParam[6];
                parameters[0] = new MpvRenderParam
                {
                    Type = LibMpvRender.ParamSwSize,
                    Data = (IntPtr)size,
                };
                parameters[1] = new MpvRenderParam
                {
                    Type = LibMpvRender.ParamSwFormat,
                    Data = _format,
                };
                parameters[2] = new MpvRenderParam
                {
                    Type = LibMpvRender.ParamSwStride,
                    Data = (IntPtr)(&strideValue),
                };
                parameters[3] = new MpvRenderParam
                {
                    Type = LibMpvRender.ParamSwPointer,
                    Data = buffer,
                };
                parameters[4] = new MpvRenderParam
                {
                    Type = LibMpvRender.ParamBlockForTargetTime,
                    Data = (IntPtr)(&blockForTargetTime),
                };
                parameters[5] = default;

                int error = LibMpvRender.mpv_render_context_render(_renderContext, (IntPtr)parameters);
                if (error < 0)
                {
                    Debug.WriteLine($"[Video] libmpv 视频渲染失败：{LibMpv.ErrorString(error)}");
                    return false;
                }
            }

            return true;
        }
    }

    // 即使收到回调也不一定有新画面。窗口重建、暂停时的缩放需要重绘最后一帧。
    private bool ShouldDraw(bool redraw)
    {
        if (_disposed)
        {
            return false;
        }

        var updated = (LibMpvRender.mpv_render_context_update(_renderContext) & LibMpvRender.UpdateFrame) != 0;
        _hasFrame |= updated;
        return updated || (redraw && _hasFrame);
    }

    public unsafe bool RenderTexture(IntPtr texture, bool redraw)
    {
        lock (_gate)
        {
            if (!ShouldDraw(redraw))
            {
                return false;
            }

            // mpv_d3d11_fbo 只包含一个 ID3D11Texture2D*，由调用方持有至渲染结束。
            int block = 0;
            var parameters = stackalloc MpvRenderParam[3];
            parameters[0] = new MpvRenderParam { Type = LibMpvRender.ParamD3D11Fbo, Data = (IntPtr)(&texture) };
            parameters[1] = new MpvRenderParam { Type = LibMpvRender.ParamBlockForTargetTime, Data = (IntPtr)(&block) };
            parameters[2] = default;
            int error = LibMpvRender.mpv_render_context_render(_renderContext, (IntPtr)parameters);
            if (error < 0)
            {
                throw new InvalidOperationException($"D3D11 渲染失败：{LibMpv.ErrorString(error)}");
            }

            return true;
        }
    }

    public unsafe void SkipFrame()
    {
        lock (_gate)
        {
            if (!ShouldDraw(false))
            {
                return;
            }

            int skip = 1;
            int block = 0;
            var parameters = stackalloc MpvRenderParam[3];
            parameters[0] = new MpvRenderParam { Type = LibMpvRender.ParamSkipRendering, Data = (IntPtr)(&skip) };
            parameters[1] = new MpvRenderParam { Type = LibMpvRender.ParamBlockForTargetTime, Data = (IntPtr)(&block) };
            parameters[2] = default;
            LibMpvRender.mpv_render_context_render(_renderContext, (IntPtr)parameters);
        }
    }

    /// <summary>释放渲染上下文；必须在 mpv 核心销毁前调用。</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _frameAvailable = null;

            if (_renderContext != IntPtr.Zero)
            {
                LibMpvRender.mpv_render_context_set_update_callback(_renderContext, IntPtr.Zero, IntPtr.Zero);
                LibMpvRender.mpv_render_context_free(_renderContext);
                _renderContext = IntPtr.Zero;
            }

            if (_self.IsAllocated)
            {
                _self.Free();
            }

            if (_format != IntPtr.Zero)
            {
                Marshal.FreeCoTaskMem(_format);
                _format = IntPtr.Zero;
            }
        }
    }

    /// <summary>libmpv 回调入口；不能在这里调用其他 mpv API，也不能持有托管委托。</summary>
    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnFrameAvailable(IntPtr userData)
    {
        if (userData == IntPtr.Zero)
        {
            return;
        }

        try
        {
            if (GCHandle.FromIntPtr(userData).Target is MpvRenderContext renderer)
            {
                renderer.NotifyFrameAvailable();
            }
        }
        catch (Exception exception)
        {
            Debug.WriteLine($"[Video] 处理 libmpv 渲染通知失败：{exception.Message}");
        }
    }

    /// <summary>转交帧通知；调用方负责切回 UI 线程。</summary>
    private void NotifyFrameAvailable()
    {
        // mpv 在取消注册时可能等待回调返回；回调绝不能争用 Dispose 持有的锁。
        Volatile.Read(ref _frameAvailable)?.Invoke();
    }
}

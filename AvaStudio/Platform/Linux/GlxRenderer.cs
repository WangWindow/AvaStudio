#if LINUX
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using AvaStudio.Playback.Mpv;

namespace AvaStudio.Platform.Linux;

/// <summary>
/// GLX context、mpv_render_context 和交换缓冲区始终由同一个线程操作。
/// 帧通知只唤醒工作线程，退出时先注销回调再释放它所引用的句柄。
/// </summary>
internal sealed partial class GlxRenderer
{
    private readonly int _signal;
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task _loop;
    private volatile bool _stopping;

    private GlxRenderer(IntPtr display, nuint window, IntPtr mpv)
    {
        const int closeOnExec = 0x80000, nonblocking = 0x800;
        _signal = eventfd(0, closeOnExec | nonblocking);
        if (_signal == -1)
        {
            throw new InvalidOperationException("无法创建帧通知文件描述符");
        }

        _loop = Task.Factory.StartNew(() => RenderLoop(display, window, mpv),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    // 调用方在后台初始化 libmpv。返回之前必须确认渲染 API 可用，之后才能发送 loadfile。
    internal static GlxRenderer Start(IntPtr display, nuint window, IntPtr mpv)
    {
        var renderer = new GlxRenderer(display, window, mpv);
        try
        {
            renderer._ready.Task.GetAwaiter().GetResult();
            return renderer;
        }
        catch
        {
            renderer.StopAsync().GetAwaiter().GetResult();
            throw;
        }
    }

    internal async Task StopAsync()
    {
        _stopping = true;
        eventfd_write(_signal, 1);
        try
        {
            await _loop.ConfigureAwait(false);
        }
        finally
        {
            close(_signal);
        }
    }

    private unsafe void RenderLoop(IntPtr hostDisplay, nuint window, IntPtr mpv)
    {
        IntPtr display = IntPtr.Zero;
        IntPtr context = IntPtr.Zero;
        IntPtr render = IntPtr.Zero;
        try
        {
            // 本线程独占一条 X 连接，不能消费 AwAUI 的输入和窗口事件。
            display = XOpenDisplay(XDisplayString(hostDisplay));
            if (display == IntPtr.Zero)
            {
                throw new InvalidOperationException("无法连接到 X11 显示器");
            }

            const int exposureMask = 1 << 15, structureNotifyMask = 1 << 17;
            XSelectInput(display, window, exposureMask | structureNotifyMask);
            context = CreateContext(display, window);
            render = CreateRenderer(display, mpv);
            LibMpvRender.mpv_render_context_set_update_callback(render,
                (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, void>)&Wake, _signal);
            _ready.SetResult();

            Pump(display, window, render);
        }
        catch (Exception e) when (!_ready.Task.IsCompleted)
        {
            _ready.TrySetException(e);
        }
        finally
        {
            if (render != IntPtr.Zero)
            {
                LibMpvRender.mpv_render_context_set_update_callback(render, IntPtr.Zero, IntPtr.Zero);
                LibMpvRender.mpv_render_context_free(render);
            }

            if (context != IntPtr.Zero)
            {
                glXMakeCurrent(display, 0, IntPtr.Zero);
                glXDestroyContext(display, context);
            }

            if (display != IntPtr.Zero)
            {
                XCloseDisplay(display);
            }
        }
    }

    private unsafe void Pump(IntPtr display, nuint window, IntPtr render)
    {
        // 暂停时 mpv 不再请求新帧。监听 Expose / ConfigureNotify 才能在全屏、解除遮挡、
        // 重新挂载后恢复最后一帧。poll 同时等待视频和 X11，无定时器或空转。
        const short input = 1;
        var fds = stackalloc PollDescriptor[2];
        fds[0] = new() { File = _signal, Events = input };
        fds[1] = new() { File = XConnectionNumber(display), Events = input };
        var xEvent = stackalloc nint[24]; // XEvent 的联合体大小
        var layoutChanged = true;
        WindowAttributes attributes = default;
        while (!_stopping)
        {
            if (!layoutChanged && XPending(display) == 0)
            {
                if (poll(fds, 2, -1) < 0)
                {
                    if (Marshal.GetLastPInvokeError() == 4) // EINTR
                    {
                        continue;
                    }

                    break;
                }

                if (_stopping || (fds[1].ReturnedEvents & ~input) != 0)
                {
                    break;
                }
            }

            while (XPending(display) > 0)
            {
                XNextEvent(display, (IntPtr)xEvent);
                layoutChanged = true;
            }

            var frameRequested = eventfd_read(_signal, out _) == 0;
            if (layoutChanged)
            {
                XGetWindowAttributes(display, window, out attributes);
            }

            if (frameRequested || layoutChanged)
            {
                var visible = attributes.MapState == 2; // IsViewable
                Draw(display, window, render, visible ? attributes.Width : 0, visible ? attributes.Height : 0);
            }

            layoutChanged = false;
        }
    }

    private static unsafe void Draw(IntPtr display, nuint window, IntPtr render, int width, int height)
    {
        var fbo = new MpvOpenGlFbo { Width = width, Height = height };
        int flipY = 1, block = 0, skip = width <= 0 || height <= 0 ? 1 : 0;
        var args = stackalloc MpvRenderParam[5];
        args[0] = new() { Type = LibMpvRender.ParamOpenGlFbo, Data = (IntPtr)(&fbo) };
        args[1] = new() { Type = LibMpvRender.ParamFlipY, Data = (IntPtr)(&flipY) };
        args[2] = new() { Type = LibMpvRender.ParamBlockForTargetTime, Data = (IntPtr)(&block) };
        args[3] = new() { Type = LibMpvRender.ParamSkipRendering, Data = (IntPtr)(&skip) };
        args[4] = default;
        if (LibMpvRender.mpv_render_context_render(render, (IntPtr)args) >= 0 && skip == 0)
        {
            glXSwapBuffers(display, window);
        }
    }

    private static unsafe IntPtr CreateRenderer(IntPtr display, IntPtr mpv)
    {
        var init = new MpvOpenGlInitParams
        {
            GetProcAddress = (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr>)&GetProcAddress,
        };
        fixed (byte* api = "opengl"u8)
        {
            var args = stackalloc MpvRenderParam[4];
            args[0] = new() { Type = LibMpvRender.ParamApiType, Data = (IntPtr)api };
            args[1] = new() { Type = LibMpvRender.ParamOpenGlInitParams, Data = (IntPtr)(&init) };
            args[2] = new() { Type = LibMpvRender.ParamX11Display, Data = display };
            args[3] = default;
            var error = LibMpvRender.mpv_render_context_create(out var render, mpv, (IntPtr)args);
            return error >= 0 ? render : throw new InvalidOperationException(LibMpv.ErrorString(error));
        }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static IntPtr GetProcAddress(IntPtr _, IntPtr name) => glXGetProcAddress(name);

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void Wake(IntPtr data) => eventfd_write((int)data, 1);

    private static IntPtr CreateContext(IntPtr display, nuint window)
    {
        if (glXQueryExtension(display, out _, out _) == 0 ||
            XGetWindowAttributes(display, window, out var attributes) == 0)
        {
            throw new InvalidOperationException("当前窗口不支持 GLX");
        }

        // 必须使用继承自 AwAUI 宿主的 visual，以免非默认色深出现 BadMatch。
        const int visualIdMask = 1, glxUseGl = 1, glxDoubleBuffer = 5;
        var template = new VisualInfo { VisualId = XVisualIDFromVisual(attributes.Visual) };
        var info = XGetVisualInfo(display, visualIdMask, ref template, out _);
        if (info == IntPtr.Zero)
        {
            throw new InvalidOperationException("无法查询窗口的 X11 visual");
        }

        try
        {
            if (glXGetConfig(display, info, glxUseGl, out var gl) != 0 || gl == 0 ||
                glXGetConfig(display, info, glxDoubleBuffer, out var swap) != 0 || swap == 0)
            {
                throw new InvalidOperationException("当前 X11 visual 不支持 OpenGL 双缓冲");
            }

            var context = glXCreateContext(display, info, IntPtr.Zero, 1);
            if (context == IntPtr.Zero)
            {
                throw new InvalidOperationException("无法创建 GLX 上下文");
            }

            if (glXMakeCurrent(display, window, context) == 0)
            {
                glXDestroyContext(display, context);
                throw new InvalidOperationException("无法将 GLX 上下文绑定到窗口");
            }

            return context;
        }
        finally
        {
            XFree(info);
        }
    }

    // Xlib 的 XWindowAttributes 与 XVisualInfo，Linux x64 / arm64 均使用 LP64 ABI。
    [StructLayout(LayoutKind.Explicit, Size = 136)]
    private struct WindowAttributes
    {
        [FieldOffset(8)] public int Width;
        [FieldOffset(12)] public int Height;
        [FieldOffset(24)] public IntPtr Visual;
        [FieldOffset(92)] public int MapState;
    }

    [StructLayout(LayoutKind.Explicit, Size = 64)]
    private struct VisualInfo
    {
        [FieldOffset(8)] public nuint VisualId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PollDescriptor
    {
        public int File;
        public short Events;
        public short ReturnedEvents;
    }

    [LibraryImport("libc")]
    private static partial int eventfd(uint initial, int flags);
    [LibraryImport("libc")]
    private static partial int eventfd_write(int fd, ulong value);
    [LibraryImport("libc")]
    private static partial int eventfd_read(int fd, out ulong value);
    [LibraryImport("libc")]
    private static partial int close(int fd);
    [LibraryImport("libc", SetLastError = true)]
    private static unsafe partial int poll(PollDescriptor* descriptors, nuint count, int timeout);

    [LibraryImport("libX11.so.6")]
    private static partial IntPtr XDisplayString(IntPtr display);
    [LibraryImport("libX11.so.6")]
    private static partial IntPtr XOpenDisplay(IntPtr name);
    [LibraryImport("libX11.so.6")]
    private static partial int XCloseDisplay(IntPtr display);
    [LibraryImport("libX11.so.6")]
    private static partial int XConnectionNumber(IntPtr display);
    [LibraryImport("libX11.so.6")]
    private static partial int XSelectInput(IntPtr display, nuint window, nint mask);
    [LibraryImport("libX11.so.6")]
    private static partial int XPending(IntPtr display);
    [LibraryImport("libX11.so.6")]
    private static partial int XNextEvent(IntPtr display, IntPtr xEvent);
    [LibraryImport("libX11.so.6")]
    private static partial int XGetWindowAttributes(IntPtr display, nuint window, out WindowAttributes attributes);
    [LibraryImport("libX11.so.6")]
    private static partial nuint XVisualIDFromVisual(IntPtr visual);
    [LibraryImport("libX11.so.6")]
    private static partial IntPtr XGetVisualInfo(IntPtr display, nint mask, ref VisualInfo template, out int count);
    [LibraryImport("libX11.so.6")]
    private static partial int XFree(IntPtr data);
    [LibraryImport("libGL.so.1")]
    private static partial int glXQueryExtension(IntPtr display, out int error, out int eventBase);
    [LibraryImport("libGL.so.1")]
    private static partial int glXGetConfig(IntPtr display, IntPtr visual, int attribute, out int value);
    [LibraryImport("libGL.so.1")]
    private static partial IntPtr glXCreateContext(IntPtr display, IntPtr visual, IntPtr share, int direct);
    [LibraryImport("libGL.so.1")]
    private static partial int glXMakeCurrent(IntPtr display, nuint window, IntPtr context);
    [LibraryImport("libGL.so.1")]
    private static partial void glXSwapBuffers(IntPtr display, nuint window);
    [LibraryImport("libGL.so.1")]
    private static partial void glXDestroyContext(IntPtr display, IntPtr context);
    [LibraryImport("libGL.so.1")]
    private static partial IntPtr glXGetProcAddress(IntPtr name);
}
#endif

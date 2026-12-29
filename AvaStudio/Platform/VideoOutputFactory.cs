using AwAUI.UI;
using AvaStudio.Services.Settings;

namespace AvaStudio.Platform;

public static class VideoOutputFactory
{
    // 没有显卡的 X11 会话也可能提供 EGL（Mesa llvmpipe）。用 CPU 模拟 GPU 上传和
    // 合成每一帧会比直接软件绘制更慢。显式选择的 AwAUI 后端仍由框架处理。
    public static bool PreferGpuCompositor =>
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("AWAUI_RENDERER")) || HasGraphicsDevice;

    private static bool HasGraphicsDevice => !OperatingSystem.IsLinux() ||
        (Environment.GetEnvironmentVariable("LIBGL_ALWAYS_SOFTWARE") is not ("1" or "true") &&
         (Directory.Exists("/dev/dri") || File.Exists("/dev/nvidiactl") || File.Exists("/dev/dxg")));

    /// <summary>原生窗口必须在 UI 线程创建。拿不到有效句柄时退回 AwAUI 合成视频。</summary>
    public static IVideoOutput Create(Window? window, AppSettingsService settings, Action<Action> post, Action outputChanged)
    {
        var handle = window?.TryGetPlatformHandle();
#if WINDOWS
        if ((settings.UseGpuVideoRendering || settings.UseNativeVideoRendering)
            && handle is { HandleDescriptor: "HWND", IsValid: true } hwnd
            && Windows.WindowsNativeVideoOutput.TryCreate(hwnd.Handle, settings.UseGpuVideoRendering) is { } windows)
        {
            return windows;
        }
#elif LINUX
        var mode = Environment.GetEnvironmentVariable("AVASTUDIO_LINUX_VIDEO");
        var useNative = string.Equals(mode, "gpu", StringComparison.OrdinalIgnoreCase)
            || (string.IsNullOrEmpty(mode) && HasGraphicsDevice);
        if (useNative && handle is { HandleDescriptor: "XID", IsValid: true } xid
            && Linux.X11VideoOutput.TryCreate(xid, post, outputChanged) is { } linux)
        {
            return linux;
        }
#endif
        return new SoftwareVideoOutput(post);
    }
}

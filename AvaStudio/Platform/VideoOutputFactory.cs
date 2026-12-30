using AwAUI.Graphics.Interop;
using AwAUI.UI;
using AvaStudio.Services.Settings;

namespace AvaStudio.Platform;

public static class VideoOutputFactory
{
    // WARP 和 Mesa llvmpipe 都可能在没有显卡时创建成功。用 CPU 模拟 GPU 上传和
    // 合成每一帧会比直接软件绘制更慢。显式选择的 AwAUI 后端仍由框架处理。
    public static bool PreferGpuCompositor =>
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("AWAUI_RENDERER")) || HasGraphicsDevice;

#if WINDOWS
    private static bool HasGraphicsDevice => Windows.D3D11VideoDevice.HasHardware;
#else
    private static bool HasGraphicsDevice => !OperatingSystem.IsLinux() ||
        (Environment.GetEnvironmentVariable("LIBGL_ALWAYS_SOFTWARE") is not ("1" or "true") &&
         (Directory.Exists("/dev/dri") || File.Exists("/dev/nvidiactl") || File.Exists("/dev/dxg")));

#endif

    public static IVideoOutput Create(Window? window, AppSettingsService settings, Action<Action> post,
        Action outputChanged, GpuInteropFeature? interop, Action recover)
    {
#if WINDOWS
        if (settings.VideoRendering != VideoRenderingMode.Software && interop is not null)
        {
            return new CompositedVideoOutput(post, () => new Windows.D3D11VideoDevice(interop),
                settings.VideoRendering == VideoRenderingMode.HighQuality, recover);
        }
#elif LINUX
        var handle = window?.TryGetPlatformHandle();
        var mode = Environment.GetEnvironmentVariable("AVASTUDIO_LINUX_VIDEO");
        var useNative = string.Equals(mode, "gpu", StringComparison.OrdinalIgnoreCase)
            || (string.IsNullOrEmpty(mode) && HasGraphicsDevice);
        if (useNative && handle is { HandleDescriptor: "XID", IsValid: true } xid
            && Linux.X11VideoOutput.TryCreate(xid, post, outputChanged) is { } linux)
        {
            return linux;
        }
#endif
        return new CompositedVideoOutput(post);
    }
}

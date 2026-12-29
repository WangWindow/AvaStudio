using AwAUI.UI;
using AvaStudio.Services.Settings;

namespace AvaStudio.Platform;

public static class VideoOutputFactory
{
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
            || (string.IsNullOrEmpty(mode) && Directory.Exists("/dev/dri"));
        if (useNative && handle is { HandleDescriptor: "XID", IsValid: true } xid
            && Linux.X11VideoOutput.TryCreate(xid, post, outputChanged) is { } linux)
        {
            return linux;
        }
#endif
        return new SoftwareVideoOutput(post);
    }
}

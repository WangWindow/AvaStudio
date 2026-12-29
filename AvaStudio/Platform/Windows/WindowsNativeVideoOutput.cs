#if WINDOWS
using System.Runtime.InteropServices;
using AwAUI.Platform;
using AwAUI.UI;

namespace AvaStudio.Platform.Windows;

/// <summary>父窗口和裁剪由 AwAUI 管理。只有在 mpv 已经关闭后才销毁子窗口。</summary>
internal sealed partial class WindowsNativeVideoOutput : INativeVideoOutput
{
    private IntPtr _handle;

    private WindowsNativeVideoOutput(IntPtr handle, bool highQuality)
    {
        _handle = handle;
        HighQuality = highQuality;
    }

    public long WindowId => _handle.ToInt64();
    public bool HighQuality { get; }

    public Node Surface => new NativeViewHost(new NativeViewHandle(_handle, "HWND"))
    {
        Class = "video-output",
    };

    public static WindowsNativeVideoOutput? TryCreate(IntPtr parent, bool highQuality)
    {
        const uint child = 0x40000000;
        const uint clipSiblings = 0x04000000;
        const uint clipChildren = 0x02000000;
        const uint disabled = 0x08000000;
        var handle = CreateWindowExW(0, "STATIC", string.Empty, child | clipSiblings | clipChildren | disabled,
            0, 0, 1, 1, parent, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        return handle == IntPtr.Zero ? null : new WindowsNativeVideoOutput(handle, highQuality);
    }

    public void Dispose()
    {
        if (_handle != IntPtr.Zero)
        {
            DestroyWindow(_handle);
            _handle = IntPtr.Zero;
        }
    }

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial IntPtr CreateWindowExW(uint exStyle, string className, string windowName, uint style,
        int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr parameter);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyWindow(IntPtr handle);
}
#endif

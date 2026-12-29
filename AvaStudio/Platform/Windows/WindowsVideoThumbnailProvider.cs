#if WINDOWS
using System;
using System.IO;
using System.Runtime.InteropServices;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Imaging;
using AvaStudio.Services.Library;

namespace AvaStudio.Platform.Windows;

/// <summary>
/// 使用 Windows Shell 的 <c>IShellItemImageFactory</c> 从视频文件中提取缩略图。
/// Shell 会调用系统已注册的缩略图处理器（视频解码器）取帧并缩放，因此不需要额外引入解码库；
/// 当系统没有对应处理器、文件损坏或缩略图缓存不可用时返回 null，
/// 由资料库按“没有封面”处理，绝不让扫描因缩略图失败而中断。
/// </summary>
public sealed partial class WindowsVideoThumbnailProvider : IVideoThumbnailProvider
{
    /// <summary>
    /// 只接受真实缩略图；没有缩略图处理器时直接失败，避免回退成文件类型图标。
    /// 这里刻意不传 <c>SIIGBF_BIGGERSIZEOK</c>：实测该标志会让 Shell 返回 768px 级别的
    /// 缓存图，PNG 体积成倍增加，而界面只按 320px 宽度解码，得不偿失。
    /// </summary>
    private const int SiigbfThumbnailOnly = 0x00000008;

    /// <summary>BGRA 像素、无压缩的 DIB 格式。</summary>
    private const uint BiRgb = 0;

    /// <summary>DIB 使用调用方提供的像素缓冲区。</summary>
    private const uint DibRgbColors = 0;

    /// <inheritdoc />
    public byte[]? GetThumbnail(string videoPath, int width, int height)
    {
        if (string.IsNullOrWhiteSpace(videoPath) || width <= 0 || height <= 0)
        {
            return null;
        }

        // 资料库在工作线程并行读取。每个成功的 CoInitializeEx（包括 S_FALSE）须配对释放。
        const int rpcChangedMode = unchecked((int)0x80010106);
        var initialized = CoInitializeEx(IntPtr.Zero, 0);
        if (initialized < 0 && initialized != rpcChangedMode)
        {
            return null;
        }

        var hBitmap = IntPtr.Zero;
        var factory = IntPtr.Zero;
        try
        {
            var iid = new Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"); // IID_IShellItemImageFactory
            var result = SHCreateItemFromParsingName(videoPath, IntPtr.Zero, in iid, out factory);
            if (result < 0 || factory == IntPtr.Zero)
            {
                return null;
            }

            // 此接口在 IUnknown 的三个槽位之后只有 GetImage。显式 ABI 可用于 NativeAOT，
            // 不需要动态 COM 包装器或保留基于反射的封送代码。
            unsafe
            {
                var table = *(IntPtr**)factory;
                var getImage = (delegate* unmanaged[Stdcall]<IntPtr, SIZE, uint, out IntPtr, int>)table[3];
                result = getImage(factory, new SIZE { cx = width, cy = height }, SiigbfThumbnailOnly, out hBitmap);
            }

            return result >= 0 && hBitmap != IntPtr.Zero ? ConvertToPng(hBitmap) : null;
        }
        catch (Exception exception) when (
            exception is COMException
                or IOException
                or UnauthorizedAccessException
                or ArgumentException
                or InvalidOperationException
                or NotSupportedException
                or OutOfMemoryException)
        {
            // 缩略图是可选内容：编解码器缺失、文件损坏或图像编码器
            // 尚未就绪时按无封面处理，扫描继续。
            return null;
        }
        finally
        {
            if (hBitmap != IntPtr.Zero)
            {
                _ = DeleteObject(hBitmap);
            }

            if (factory != IntPtr.Zero)
            {
                Marshal.Release(factory);
            }

            if (initialized >= 0)
            {
                CoUninitialize();
            }
        }
    }

    /// <summary>把 Shell 返回的 HBITMAP 转换为 PNG 字节；失败时返回 null。</summary>
    private static byte[]? ConvertToPng(IntPtr hBitmap)
    {
        var source = default(BITMAP);
        if (GetObject(hBitmap, Marshal.SizeOf<BITMAP>(), ref source) == 0)
        {
            return null;
        }

        var width = source.bmWidth;
        var height = source.bmHeight;
        if (width <= 0 || height <= 0)
        {
            return null;
        }

        // 32 位 DIB 和 AwAUI 位图均使用每行 width * 4 字节的 BGRA 布局。
        // 负高度表示从上至下。直接写入目标，避免额外分配和复制整帧。
        using var target = new Bitmap(new PixelSize(width, height), PixelFormat.Bgra8888);
        var header = new BITMAPINFOHEADER
        {
            biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
            biWidth = width,
            biHeight = -height,
            biPlanes = 1,
            biBitCount = 32,
            biCompression = BiRgb,
        };
        var info = new BITMAPINFO { bmiHeader = header, bmiColors = 0 };

        var deviceContext = CreateCompatibleDC(IntPtr.Zero);
        if (deviceContext == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            if (GetDIBits(deviceContext, hBitmap, 0, (uint)height, target.Address, ref info, DibRgbColors) != height)
            {
                return null;
            }

            VideoBitmap.MakeOpaque(target);
            return PngCodec.Encode(target);
        }
        finally
        {
            _ = DeleteDC(deviceContext);
        }
    }

    /// <summary>Win32 SIZE，字段顺序与原生定义一致。</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE
    {
        public int cx;
        public int cy;
    }

    /// <summary>GDI BITMAP 信息，用于读取 Shell 返回位图的真实尺寸。</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAP
    {
        public int bmType;
        public int bmWidth;
        public int bmHeight;
        public int bmWidthBytes;
        public ushort bmPlanes;
        public ushort bmBitsPixel;
        public IntPtr bmBits;
    }

    /// <summary>DIB 头；GetDIBits 时描述目标像素缓冲区格式。</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    /// <summary>BITMAPINFOHEADER 加一个调色板占位项，满足 GetDIBits 的缓冲区长度要求。</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
    }

    [LibraryImport("ole32.dll")]
    private static partial int CoInitializeEx(IntPtr reserved, uint apartment);

    [LibraryImport("ole32.dll")]
    private static partial void CoUninitialize();

    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int SHCreateItemFromParsingName(
        string pszPath, IntPtr pbc, in Guid riid, out IntPtr ppv);

    [LibraryImport("gdi32.dll", EntryPoint = "GetObjectW")]
    private static partial int GetObject(IntPtr hObject, int cbSize, ref BITMAP lpvObject);

    [LibraryImport("gdi32.dll")]
    private static partial IntPtr CreateCompatibleDC(IntPtr hdc);

    [LibraryImport("gdi32.dll")]
    private static partial int DeleteDC(IntPtr hdc);

    [LibraryImport("gdi32.dll")]
    private static partial int DeleteObject(IntPtr hObject);

    [LibraryImport("gdi32.dll")]
    private static partial int GetDIBits(
        IntPtr hdc,
        IntPtr hbm,
        uint start,
        uint cLines,
        IntPtr lpvBits,
        ref BITMAPINFO lpbmi,
        uint usage);
}
#endif

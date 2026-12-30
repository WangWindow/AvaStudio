#if WINDOWS
using System.Runtime.InteropServices;
using AwAUI;
using AwAUI.Graphics.Interop;
using AvaStudio.Playback.Mpv;

namespace AvaStudio.Platform.Windows;

/// <summary>
/// libmpv 会更改 immediate context 绑定的着色器和状态，因此不能直接借用 AwAUI
/// 的设备。两个设备各自提交命令，只通过有键互斥量保护的 DXGI 纹理交换画面。
/// </summary>
internal sealed class D3D11VideoDevice : IVideoDevice
{
    private readonly GpuInteropFeature _interop;
    private nint _handle;

    internal static bool HasHardware { get; } = D3D11Native.SupportsHardware();
    public nint Handle => _handle;

    public D3D11VideoDevice(GpuInteropFeature interop)
    {
        if (!interop.IsAvailable || !interop.SupportedHandleKinds.Contains(ExternalGpuHandleKind.DxgiNtHandle)
            || !interop.SupportedSyncKinds.Contains(ExternalGpuSyncKind.DxgiKeyedMutex))
        {
            throw new NotSupportedException("D3D11 texture sharing unavailable");
        }

        _interop = interop;
        _handle = D3D11Native.CreateDevice(HasHardware);
        VideoDiagnostics.Write(HasHardware ? "device hardware" : "device WARP");
    }

    public IVideoFrame CreateFrame(PixelSize size) => new SharedFrame(_interop, _handle, size);

    public void Dispose() => D3D11Native.Release(ref _handle);

    private sealed class SharedFrame : IVideoFrame
    {
        // 前后帧交替提交。双方拿到同一个键后归还原键，让暂停时的界面可以反复采样。
        private static readonly ExternalGpuFrameSync Sync = new()
        {
            Kind = ExternalGpuSyncKind.DxgiKeyedMutex,
            AcquireKey = 0,
            ReleaseKey = 0,
        };

        private readonly ImportedGpuTexture _image;
        private nint _texture;
        private nint _mutex;

        public PixelSize Size => _image.Size;

        public SharedFrame(GpuInteropFeature interop, nint device, PixelSize size)
        {
            _texture = D3D11Native.CreateTexture(device, size);
            try
            {
                _mutex = D3D11Native.GetMutex(_texture);
                var shared = D3D11Native.ShareTexture(_texture);
                try
                {
                    _image = interop.ImportTexture(new ExternalGpuTextureDesc
                    {
                        HandleKind = ExternalGpuHandleKind.DxgiNtHandle,
                        Handle = shared,
                        Width = size.Width,
                        Height = size.Height,
                        Format = ExternalGpuPixelFormat.Bgra8Unorm,
                        TopLeftOrigin = true,
                        IsPremultiplied = true,
                    });
                }
                finally
                {
                    // OpenSharedResource1 已取得独立引用，NT 句柄不交给框架。
                    D3D11Native.CloseHandle(shared);
                }
            }
            catch
            {
                D3D11Native.Release(ref _mutex);
                D3D11Native.Release(ref _texture);
                throw;
            }
        }

        public bool Render(MpvRenderContext renderer, bool redraw)
        {
            D3D11Native.Acquire(_mutex);
            try
            {
                return renderer.RenderTexture(_texture, redraw);
            }
            finally
            {
                D3D11Native.Unlock(_mutex);
            }
        }

        public void Present(GpuSurface surface)
        {
            if (!_image.IsValid)
            {
                throw new GpuInteropException("D3D11 texture invalidated");
            }

            surface.Present(_image, Sync);
        }

        public void Dispose()
        {
            _image.Dispose();
            D3D11Native.Release(ref _mutex);
            D3D11Native.Release(ref _texture);
        }
    }
}

/// <summary>仅使用 d3d11.h、dxgi.h、dxgi1_2.h 中的公开 ABI，兼容 NativeAOT。</summary>
internal static unsafe partial class D3D11Native
{
    private const uint Hardware = 1;
    private const uint Warp = 5;
    private const uint BgraSupport = 0x20;
    private const uint SdkVersion = 7;
    private const uint FeatureLevel11 = 0xb000;
    private const uint Bgra8Unorm = 87;
    private const uint BindShaderResource = 0x8;
    private const uint BindRenderTarget = 0x20;
    private const uint SharedKeyedMutex = 0x100;
    private const uint SharedNtHandle = 0x800;
    private const uint SharedReadWrite = 0x80000001;

    [StructLayout(LayoutKind.Sequential)]
    private struct Texture2DDesc
    {
        public uint Width, Height, MipLevels, ArraySize, Format, SampleCount, SampleQuality;
        public uint Usage, BindFlags, CpuAccessFlags, MiscFlags;
    }

    [LibraryImport("d3d11.dll")]
    private static partial int D3D11CreateDevice(nint adapter, uint driver, nint software, uint flags,
        uint* levels, uint count, uint sdk, nint* device, uint* featureLevel, nint* immediateContext);

    [LibraryImport("kernel32.dll")]
    internal static partial int CloseHandle(nint handle);

    internal static bool SupportsHardware()
    {
        try
        {
            uint level = FeatureLevel11, selected;
            // 只查询能力，无需保留空闲设备。无显卡环境不默认用 WARP 在 CPU 上模拟 GPU。
            return D3D11CreateDevice(0, Hardware, 0, BgraSupport, &level, 1, SdkVersion, null, &selected, null) >= 0;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    internal static nint CreateDevice(bool hardware)
    {
        uint level = FeatureLevel11;
        nint result;
        Check(D3D11CreateDevice(0, hardware ? Hardware : Warp, 0, BgraSupport,
            &level, 1, SdkVersion, &result, null, null), "D3D11CreateDevice");
        return result;
    }

    internal static nint CreateTexture(nint device, PixelSize size)
    {
        var desc = new Texture2DDesc
        {
            Width = (uint)size.Width, Height = (uint)size.Height,
            ArraySize = 1, MipLevels = 1, SampleCount = 1,
            Format = Bgra8Unorm, BindFlags = BindRenderTarget | BindShaderResource,
            MiscFlags = SharedNtHandle | SharedKeyedMutex,
        };
        nint result;
        var create = (delegate* unmanaged[Stdcall]<nint, Texture2DDesc*, nint, nint*, int>)Slot(device, 5);
        Check(create(device, &desc, 0, &result), "ID3D11Device.CreateTexture2D");
        return result;
    }

    internal static nint ShareTexture(nint texture)
    {
        nint resource = Query(texture, new Guid("30961379-4609-4a41-998e-54fe567ee0c1"));
        try
        {
            nint shared;
            var share = (delegate* unmanaged[Stdcall]<nint, nint, uint, nint, nint*, int>)Slot(resource, 13);
            Check(share(resource, 0, SharedReadWrite, 0, &shared), "IDXGIResource1.CreateSharedHandle");
            return shared;
        }
        finally
        {
            Release(ref resource);
        }
    }

    internal static nint GetMutex(nint texture) => Query(texture, new Guid("9d8e1289-d7b3-465f-8126-250e349af85d"));

    internal static void Acquire(nint mutex)
    {
        var acquire = (delegate* unmanaged[Stdcall]<nint, ulong, uint, int>)Slot(mutex, 8);
        Check(acquire(mutex, 0, 100), "IDXGIKeyedMutex.AcquireSync");
    }

    internal static void Unlock(nint mutex)
    {
        var release = (delegate* unmanaged[Stdcall]<nint, ulong, int>)Slot(mutex, 9);
        Check(release(mutex, 0), "IDXGIKeyedMutex.ReleaseSync");
    }

    private static nint Query(nint obj, Guid iid)
    {
        nint result;
        var query = (delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Slot(obj, 0);
        Check(query(obj, &iid, &result), "IUnknown.QueryInterface");
        return result;
    }

    internal static void Release(ref nint handle)
    {
        var obj = Interlocked.Exchange(ref handle, 0);
        if (obj != 0)
        {
            var release = (delegate* unmanaged[Stdcall]<nint, uint>)Slot(obj, 2);
            release(obj);
        }
    }

    private static nint Slot(nint obj, int index) => (*(nint**)obj)[index];

    private static void Check(int hr, string operation)
    {
        // WAIT_TIMEOUT / WAIT_ABANDONED 都是正值，但此时不能写纹理。
        if (hr != 0)
        {
            throw new GpuInteropException($"{operation} failed (0x{hr:X8})");
        }
    }
}
#endif

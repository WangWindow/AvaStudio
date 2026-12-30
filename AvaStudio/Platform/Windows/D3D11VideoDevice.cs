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
    private readonly Lock _gate = new();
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

    public IVideoFrame CreateFrame(PixelSize size)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_handle == 0, this);
            return new SharedFrame(_interop, _handle, size);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            D3D11Native.Release(ref _handle);
        }
    }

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

    [StructLayout(LayoutKind.Sequential)]
    private struct AdapterDesc1
    {
        public fixed char Description[128];
        public uint VendorId, DeviceId, SubSysId, Revision;
        public nuint DedicatedVideoMemory, DedicatedSystemMemory, SharedSystemMemory;
        public uint LuidLow, LuidHigh, Flags;
    }

    [LibraryImport("dxgi.dll")]
    private static partial int CreateDXGIFactory1(Guid* iid, nint* factory);

    [LibraryImport("d3d11.dll")]
    private static partial int D3D11CreateDevice(nint adapter, uint driver, nint software, uint flags,
        uint* levels, uint count, uint sdk, nint* device, uint* featureLevel, nint* immediateContext);

    [LibraryImport("kernel32.dll")]
    internal static partial int CloseHandle(nint handle);

    internal static bool SupportsHardware()
    {
        // D3D11_DRIVER_TYPE_HARDWARE 在仅有 Microsoft Basic Render Driver 的系统上
        // 也可能成功。检查 DXGI 第一个适配器，和 AwAUI 使用的默认设备保持一致。
        nint factory = 0, adapter = 0;
        try
        {
            var iid = new Guid("770aae78-f26f-4dba-a829-253c83d1b387");
            Check(CreateDXGIFactory1(&iid, &factory), "CreateDXGIFactory1");
            var enumerate = (delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Slot(factory, 12);
            Check(enumerate(factory, 0, &adapter), "IDXGIFactory1.EnumAdapters1");
            var describe = (delegate* unmanaged[Stdcall]<nint, AdapterDesc1*, int>)Slot(adapter, 10);
            AdapterDesc1 desc;
            Check(describe(adapter, &desc), "IDXGIAdapter1.GetDesc1");
            VideoDiagnostics.Write($"adapter {desc.VendorId:X4}:{desc.DeviceId:X4} flags={desc.Flags}");
            const uint software = 2;
            return (desc.Flags & software) == 0 && !(desc.VendorId == 0x1414 && desc.DeviceId == 0x8c);
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or GpuInteropException)
        {
            VideoDiagnostics.Write(e.Message);
            return false;
        }
        finally
        {
            Release(ref adapter);
            Release(ref factory);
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

using System.Runtime.InteropServices;
using Vortice.Direct3D11;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;
using static RemoteDesktop.Spike.Native.NativeMethods;

namespace RemoteDesktop.Spike.Capture;

/// <summary>Minimal COM/WinRT plumbing that Windows Graphics Capture needs from a classic Win32 app.</summary>
internal static unsafe class GraphicsCaptureInterop
{
    private static readonly Guid IidGraphicsCaptureItemInterop = new("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356");
    private static readonly Guid IidGraphicsCaptureItem = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
    private static readonly Guid IidDxgiInterfaceAccess = new("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1");
    private static readonly Guid IidTexture2D = new("6F15AAF2-D208-4E89-9AB4-489535D34F9C");

    public static GraphicsCaptureItem CreateItemForMonitor(nint monitor)
    {
        const string className = "Windows.Graphics.Capture.GraphicsCaptureItem";
        Check(WindowsCreateString(className, className.Length, out nint hstring), "WindowsCreateString");
        try
        {
            Check(RoGetActivationFactory(hstring, IidGraphicsCaptureItemInterop, out nint factory),
                "RoGetActivationFactory(IGraphicsCaptureItemInterop)");
            try
            {
                // IGraphicsCaptureItemInterop derives from IUnknown (3 slots): CreateForWindow = 3, CreateForMonitor = 4
                var vtable = *(nint**)factory;
                var createForMonitor = (delegate* unmanaged[Stdcall]<nint, nint, Guid*, nint*, int>)vtable[4];
                nint itemPtr = 0;
                var iid = IidGraphicsCaptureItem;
                Check(createForMonitor(factory, monitor, &iid, &itemPtr), "CreateForMonitor");
                if (itemPtr == 0) throw new COMException("CreateForMonitor returned no item (invalid monitor handle?)");
                try
                {
                    return MarshalInspectable<GraphicsCaptureItem>.FromAbi(itemPtr);
                }
                finally
                {
                    Marshal.Release(itemPtr);
                }
            }
            finally
            {
                Marshal.Release(factory);
            }
        }
        finally
        {
            WindowsDeleteString(hstring);
        }
    }

    public static IDirect3DDevice CreateWinRtDevice(ID3D11Device device)
    {
        using var dxgi = device.QueryInterface<Vortice.DXGI.IDXGIDevice>();
        Check(CreateDirect3D11DeviceFromDXGIDevice(dxgi.NativePointer, out nint ptr), "CreateDirect3D11DeviceFromDXGIDevice");
        try
        {
            return MarshalInterface<IDirect3DDevice>.FromAbi(ptr);
        }
        finally
        {
            Marshal.Release(ptr);
        }
    }

    /// <summary>Returns a Vortice texture wrapping the surface of a captured frame. Caller disposes it.</summary>
    public static ID3D11Texture2D GetTexture(IDirect3DSurface surface)
    {
        nint surfacePtr = MarshalInterface<IDirect3DSurface>.FromManaged(surface);
        try
        {
            var iidAccess = IidDxgiInterfaceAccess;
            Check(Marshal.QueryInterface(surfacePtr, in iidAccess, out nint access), "QueryInterface(IDirect3DDxgiInterfaceAccess)");
            try
            {
                // IUnknown (3); GetInterface = 3
                var vtable = *(nint**)access;
                var getInterface = (delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)vtable[3];
                nint texturePtr;
                var iid = IidTexture2D;
                Check(getInterface(access, &iid, &texturePtr), "GetInterface(ID3D11Texture2D)");
                return new ID3D11Texture2D(texturePtr);
            }
            finally
            {
                Marshal.Release(access);
            }
        }
        finally
        {
            Marshal.Release(surfacePtr);
        }
    }

    private static void Check(int hr, string what)
    {
        if (hr < 0) throw new COMException($"{what} failed", hr);
    }
}

using System.Runtime.InteropServices;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace SplashDown.Screen;

/// <summary>
/// Per-HWND capture through Windows.Graphics.Capture (GraphicsCaptureItem from
/// the window handle). Production callers fall back to PrintWindow when this
/// returns null (for example on protected/elevated windows or without D3D11).
/// </summary>
internal static class GraphicsCaptureBackend
{
    private const int D3D11SdkVersion = 7;
    private const uint D3D11CreateDeviceBgraSupport = 0x20;
    private const int D3DDriverTypeHardware = 1;
    private const int RoInitMultithreaded = 1;

    private static readonly Guid IidDxgiDevice = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");

    public static byte[]? TryCapture(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
        {
            return null;
        }

        Direct3D11CaptureFramePool? framePool = null;
        GraphicsCaptureSession? session = null;
        Direct3D11CaptureFrame? frame = null;

        try
        {
            var item = CreateItemForWindow(hwnd);
            if (item is null)
            {
                return null;
            }

            var device = CreateDirect3DDevice();
            if (device is null)
            {
                return null;
            }

            var size = item.Size;
            if (size.Width <= 0 || size.Height <= 0)
            {
                return null;
            }

            framePool = Direct3D11CaptureFramePool.CreateFreeThreaded(
                device,
                DirectXPixelFormat.B8G8R8A8UIntNormalized,
                2,
                size);
            session = framePool.CreateCaptureSession(item);
            session.IsCursorCaptureEnabled = false;
            session.StartCapture();

            var deadline = Environment.TickCount64 + 1500;
            while (frame is null && Environment.TickCount64 < deadline)
            {
                frame = framePool.TryGetNextFrame();
                if (frame is null)
                {
                    Thread.Sleep(10);
                }
            }

            if (frame is null)
            {
                return null;
            }

            using var bitmap = SoftwareBitmap.CreateCopyFromSurfaceAsync(
                    frame.Surface,
                    BitmapAlphaMode.Premultiplied)
                .GetAwaiter()
                .GetResult();

            return EncodePng(bitmap);
        }
        catch
        {
            return null;
        }
        finally
        {
            (frame as IDisposable)?.Dispose();
            (session as IDisposable)?.Dispose();
            (framePool as IDisposable)?.Dispose();
        }
    }

    private static byte[]? EncodePng(SoftwareBitmap bitmap)
    {
        using var stream = new InMemoryRandomAccessStream();
        var encoder = BitmapEncoder
            .CreateAsync(BitmapEncoder.PngEncoderId, stream)
            .GetAwaiter()
            .GetResult();
        encoder.SetSoftwareBitmap(bitmap);
        encoder.FlushAsync().GetAwaiter().GetResult();

        stream.Seek(0);
        var size = (int)stream.Size;
        if (size <= 0)
        {
            return null;
        }

        var bytes = new byte[size];
        using var reader = new DataReader(stream.GetInputStreamAt(0));
        reader.LoadAsync((uint)size).GetAwaiter().GetResult();
        reader.ReadBytes(bytes);
        return bytes;
    }

    private static GraphicsCaptureItem? CreateItemForWindow(IntPtr hwnd)
    {
        const string className = "Windows.Graphics.Capture.GraphicsCaptureItem";
        _ = RoInitialize(RoInitMultithreaded);

        var hr = WindowsCreateString(className, className.Length, out var hstring);
        if (hr != 0 || hstring == IntPtr.Zero)
        {
            return null;
        }

        IntPtr factoryPointer = IntPtr.Zero;
        var interopIid = typeof(IGraphicsCaptureItemInterop).GUID;
        try
        {
            hr = RoGetActivationFactory(hstring, ref interopIid, out factoryPointer);
            if (hr != 0 || factoryPointer == IntPtr.Zero)
            {
                return null;
            }

            var interop = (IGraphicsCaptureItemInterop)Marshal.GetObjectForIUnknown(factoryPointer);
            var itemIid = typeof(GraphicsCaptureItem).GUID;
            hr = interop.CreateForWindow(hwnd, ref itemIid, out var itemPointer);
            if (hr != 0 || itemPointer == IntPtr.Zero)
            {
                return null;
            }

            try
            {
                // FromAbi consumes the ABI reference on success.
                var item = WinRT.MarshalInspectable<GraphicsCaptureItem>.FromAbi(itemPointer);
                itemPointer = IntPtr.Zero;
                return item;
            }
            finally
            {
                if (itemPointer != IntPtr.Zero)
                {
                    Marshal.Release(itemPointer);
                }
            }
        }
        finally
        {
            if (factoryPointer != IntPtr.Zero)
            {
                Marshal.Release(factoryPointer);
            }

            WindowsDeleteString(hstring);
        }
    }

    private static IDirect3DDevice? CreateDirect3DDevice()
    {
        var hr = D3D11CreateDevice(
            IntPtr.Zero,
            D3DDriverTypeHardware,
            IntPtr.Zero,
            D3D11CreateDeviceBgraSupport,
            IntPtr.Zero,
            0,
            D3D11SdkVersion,
            out var d3dDevice,
            out _,
            out var immediateContext);
        if (hr != 0 || d3dDevice == IntPtr.Zero)
        {
            return null;
        }

        IntPtr dxgiDevice = IntPtr.Zero;
        var graphicsDevice = IntPtr.Zero;
        try
        {
            var iid = IidDxgiDevice;
            hr = Marshal.QueryInterface(d3dDevice, ref iid, out dxgiDevice);
            if (hr != 0 || dxgiDevice == IntPtr.Zero)
            {
                return null;
            }

            hr = CreateDirect3D11DeviceFromDXGIDevice(dxgiDevice, out graphicsDevice);
            if (hr != 0 || graphicsDevice == IntPtr.Zero)
            {
                return null;
            }

            // FromAbi consumes the ABI reference on success.
            var device = WinRT.MarshalInterface<IDirect3DDevice>.FromAbi(graphicsDevice);
            graphicsDevice = IntPtr.Zero;
            return device;
        }
        finally
        {
            if (graphicsDevice != IntPtr.Zero)
            {
                Marshal.Release(graphicsDevice);
            }

            if (dxgiDevice != IntPtr.Zero)
            {
                Marshal.Release(dxgiDevice);
            }

            if (immediateContext != IntPtr.Zero)
            {
                Marshal.Release(immediateContext);
            }

            if (d3dDevice != IntPtr.Zero)
            {
                Marshal.Release(d3dDevice);
            }
        }
    }

    [ComImport]
    [Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IGraphicsCaptureItemInterop
    {
        [PreserveSig]
        int CreateForWindow(IntPtr window, ref Guid iid, out IntPtr item);

        [PreserveSig]
        int CreateForMonitor(IntPtr monitor, ref Guid iid, out IntPtr item);
    }

    [DllImport("combase.dll")]
    private static extern int RoInitialize(int initType);

    [DllImport("combase.dll")]
    private static extern int WindowsCreateString(
        [MarshalAs(UnmanagedType.LPWStr)] string sourceString,
        int length,
        out IntPtr hstring);

    [DllImport("combase.dll")]
    private static extern int WindowsDeleteString(IntPtr hstring);

    [DllImport("combase.dll")]
    private static extern int RoGetActivationFactory(
        IntPtr activatableClassId,
        ref Guid iid,
        out IntPtr factory);

    [DllImport("d3d11.dll")]
    private static extern int D3D11CreateDevice(
        IntPtr adapter,
        int driverType,
        IntPtr software,
        uint flags,
        IntPtr featureLevels,
        uint featureLevelsCount,
        int sdkVersion,
        out IntPtr device,
        out int featureLevel,
        out IntPtr immediateContext);

    [DllImport("d3d11.dll")]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(
        IntPtr dxgiDevice,
        out IntPtr graphicsDevice);
}

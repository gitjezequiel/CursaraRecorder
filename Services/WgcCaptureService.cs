using System;
using System.Runtime.InteropServices;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Graphics.Imaging;
using WinRT;
using CursaraRecorder.Models;

namespace CursaraRecorder.Services;

/// <summary>
/// Captura con Windows Graphics Capture API.
/// Usa SoftwareBitmap.CreateCopyFromSurfaceAsync para GPU→CPU, que maneja
/// la sincronización de texturas compartidas correctamente.
/// </summary>
public sealed class WgcCaptureService : IDisposable
{
    // ── IMemoryBufferByteAccess: acceso a bytes crudos de BitmapBuffer ──────
    [ComImport]
    [Guid("5B0D3235-4DBA-4D44-865E-8F1D0E4FD04D")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private unsafe interface IMemoryBufferByteAccess
    {
        void GetBuffer(out byte* buffer, out uint capacity);
    }

    // ── IGraphicsCaptureItemInterop: crear GraphicsCaptureItem desde HWND ──
    [ComImport]
    [Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IGraphicsCaptureItemInterop
    {
        IntPtr CreateForWindow(IntPtr window, ref Guid iid);
        IntPtr CreateForMonitor(IntPtr monitor, ref Guid iid);
    }

    [DllImport("d3d11.dll", ExactSpelling = true)]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(
        IntPtr dxgiDevice, out IntPtr ppDevice);

    [DllImport("api-ms-win-core-winrt-l1-1-0.dll", CallingConvention = CallingConvention.StdCall)]
    private static extern int RoGetActivationFactory(
        IntPtr classId, ref Guid iid, out IntPtr factory);

    [DllImport("api-ms-win-core-winrt-string-l1-1-0.dll", CallingConvention = CallingConvention.StdCall)]
    private static extern int WindowsCreateString(
        [MarshalAs(UnmanagedType.LPWStr)] string s, int len, out IntPtr hstring);

    [DllImport("api-ms-win-core-winrt-string-l1-1-0.dll", CallingConvention = CallingConvention.StdCall)]
    private static extern int WindowsDeleteString(IntPtr hstring);

    private static readonly Guid s_captureItemIid =
        new("79C3F95B-31F7-4EC2-A464-632EF5D30760"); // IGraphicsCaptureItem

    // ── Recursos ─────────────────────────────────────────────────────────────
    private SharpDX.Direct3D11.Device? _d3dDevice;
    private IDirect3DDevice?           _winrtDevice;

    private GraphicsCaptureItem?        _captureItem;
    private Direct3D11CaptureFramePool? _framePool;
    private GraphicsCaptureSession?     _session;

    private byte[]?      _latestFrame;
    private readonly object _frameLock = new();
    private static readonly object s_logLock = new();

    private CaptureRegion _region = new();
    private bool          _disposed;

    public int FrameWidth  => _region.EncodingWidth;
    public int FrameHeight => _region.EncodingHeight;

    public event Action<string>? ErrorOccurred;

    // ── Inicialización ───────────────────────────────────────────────────────

    public void Configure(IntPtr windowHandle, CaptureRegion region)
    {
        _region = region;
        InitD3D();
        InitCapture(windowHandle);
    }

    private void InitD3D()
    {
        _d3dDevice = new SharpDX.Direct3D11.Device(
            SharpDX.Direct3D.DriverType.Hardware,
            SharpDX.Direct3D11.DeviceCreationFlags.BgraSupport);

        using var dxgi = _d3dDevice.QueryInterface<SharpDX.DXGI.Device>();
        int hr = CreateDirect3D11DeviceFromDXGIDevice(dxgi.NativePointer, out IntPtr ptr);
        if (hr != 0) throw new Exception($"CreateDirect3D11DeviceFromDXGIDevice hr=0x{hr:X8}");
        _winrtDevice = MarshalInterface<IDirect3DDevice>.FromAbi(ptr);
        Marshal.Release(ptr);
    }

    private void InitCapture(IntPtr hwnd)
    {
        const string cls = "Windows.Graphics.Capture.GraphicsCaptureItem";
        WindowsCreateString(cls, cls.Length, out IntPtr hstr);
        var factoryIid = typeof(IGraphicsCaptureItemInterop).GUID;
        int hr = RoGetActivationFactory(hstr, ref factoryIid, out IntPtr factoryPtr);
        WindowsDeleteString(hstr);
        if (hr != 0) throw new Exception($"RoGetActivationFactory hr=0x{hr:X8}");

        var factory = (IGraphicsCaptureItemInterop)Marshal.GetObjectForIUnknown(factoryPtr);
        Marshal.Release(factoryPtr);

        var iid = s_captureItemIid;
        IntPtr itemPtr = factory.CreateForWindow(hwnd, ref iid);
        _captureItem = MarshalInterface<GraphicsCaptureItem>.FromAbi(itemPtr);
        Marshal.Release(itemPtr);

        var sz = _captureItem.Size;

        _framePool = Direct3D11CaptureFramePool.CreateFreeThreaded(
            _winrtDevice!,
            DirectXPixelFormat.B8G8R8A8UIntNormalized,
            2,
            sz);

        _framePool.FrameArrived += OnFrameArrived;
        _session = _framePool.CreateCaptureSession(_captureItem);
        try { _session.IsCursorCaptureEnabled = false; } catch { /* < Win10 2004 */ }
    }

    // ── Control ──────────────────────────────────────────────────────────────

    public void Start() => _session?.StartCapture();

    public void Stop()
    {
        _session?.Dispose();   _session   = null;
        _framePool?.Dispose(); _framePool = null;
    }

    public byte[]? CaptureFrame()
    {
        lock (_frameLock) return _latestFrame;
    }

    // ── Llegada de frames ────────────────────────────────────────────────────

    private async void OnFrameArrived(Direct3D11CaptureFramePool sender, object args)
    {
        try
        {
            using var frame = sender.TryGetNextFrame();
            if (frame == null) return;

            // SoftwareBitmap maneja la sincronización GPU→CPU de texturas compartidas (DWM→app)
            // correctamente, a diferencia de CopyResource que ve datos sin sincronizar.
            using var bitmap = await SoftwareBitmap.CreateCopyFromSurfaceAsync(frame.Surface);
            if (bitmap == null) return;

            // Asegurar formato BGRA8 (que es lo que espera FFmpeg con -pixel_format bgra)
            SoftwareBitmap bgraSource = bitmap.BitmapPixelFormat == BitmapPixelFormat.Bgra8
                ? bitmap
                : SoftwareBitmap.Convert(bitmap, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);

            using var bmpBuffer = bgraSource.LockBuffer(BitmapBufferAccessMode.Read);
            using var reference = bmpBuffer.CreateReference();

            unsafe
            {
                // reference is a WinRT managed wrapper (IInspectable); direct C# cast to a
                // [ComImport] interface fails. Must QI through the native pointer instead.
                var byteAccessGuid = new Guid("5B0D3235-4DBA-4D44-865E-8F1D0E4FD04D");
                IntPtr nativeRef = ((WinRT.IWinRTObject)reference).NativeObject.ThisPtr;
                int hr2 = Marshal.QueryInterface(nativeRef, ref byteAccessGuid, out IntPtr byteAccessPtr);
                if (hr2 != 0 || byteAccessPtr == IntPtr.Zero) return; // can't access bytes, skip frame

                try
                {
                    var byteAccess = (IMemoryBufferByteAccess)Marshal.GetObjectForIUnknown(byteAccessPtr);
                    byteAccess.GetBuffer(out byte* ptr, out uint _);

                    var plane = bmpBuffer.GetPlaneDescription(0);
                    byte[]? pixels = CropRegion(
                        (IntPtr)ptr, plane.Stride,
                        bgraSource.PixelWidth, bgraSource.PixelHeight);

                    // Skip blank/gray frames (window occluded or not rendering).
                    // Keep _latestFrame unchanged so the encoder repeats the last good frame.
                    if (pixels != null && !IsBlankFrame(pixels))
                        lock (_frameLock) { _latestFrame = pixels; }
                }
                finally
                {
                    Marshal.Release(byteAccessPtr);
                }
            }

            if (bgraSource != bitmap) bgraSource.Dispose();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[WGC] {ex.Message}");
            // Lock prevents concurrent AppendAllText from colliding (30fps → 30 concurrent writers)
            // which would itself throw IOException and crash this async void handler.
            try
            {
                lock (s_logLock)
                {
                    System.IO.File.AppendAllText(
                        System.IO.Path.Combine(System.IO.Path.GetTempPath(), "CursaraRecorder_wgc.log"),
                        $"{ex}\n");
                }
            }
            catch { }
        }
    }

    // Samples 32 pixels spread across the frame. If every sampled pixel is pure gray
    // (R≈G≈B within ±6), the frame is considered blank — WGC delivers these when the
    // captured window is occluded and its GPU surface stops being updated.
    private static bool IsBlankFrame(byte[] pixels)
    {
        if (pixels.Length < 16) return false;
        int step = Math.Max(4, (pixels.Length / 4 / 32) * 4); // stride between sampled pixels
        for (int i = 0; i < pixels.Length - 4; i += step)
        {
            byte b = pixels[i], g = pixels[i + 1], r = pixels[i + 2];
            if (Math.Abs(r - g) > 6 || Math.Abs(r - b) > 6) return false;
        }
        return true;
    }

    private unsafe byte[]? CropRegion(IntPtr dataPtr, int rowPitch, int winW, int winH)
    {
        int cropX = Math.Clamp(_region.X, 0, winW - 2);
        int cropY = Math.Clamp(_region.Y, 0, winH - 2);
        int cropW = Math.Clamp(_region.EncodingWidth,  2, winW - cropX);
        int cropH = Math.Clamp(_region.EncodingHeight, 2, winH - cropY);
        if (cropW % 2 != 0) cropW--;
        if (cropH % 2 != 0) cropH--;
        if (cropW < 2 || cropH < 2) return null;

        byte[] result = new byte[cropW * 4 * cropH];
        byte* src = (byte*)dataPtr.ToPointer();

        fixed (byte* dst = result)
        {
            for (int y = 0; y < cropH; y++)
            {
                System.Buffer.MemoryCopy(
                    src + (cropY + y) * rowPitch + cropX * 4,
                    dst + y * cropW * 4,
                    cropW * 4, cropW * 4);
            }
        }

        return result;
    }

    // ── Dispose ──────────────────────────────────────────────────────────────

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
        _d3dDevice?.Dispose();
    }
}

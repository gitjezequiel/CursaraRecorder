using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Threading;
using Windows.Foundation;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Graphics.Imaging;
using WinRT;
using CursaraRecorder.Models;

namespace CursaraRecorder.Services;

public sealed class WgcCaptureService : IDisposable
{
    // ── COM interfaces ────────────────────────────────────────────────────────

    [ComImport, Guid("5B0D3235-4DBA-4D44-865E-8F1D0E4FD04D")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private unsafe interface IMemoryBufferByteAccess
    { void GetBuffer(out byte* buffer, out uint capacity); }

    [ComImport, Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IGraphicsCaptureItemInterop
    {
        IntPtr CreateForWindow(IntPtr window, ref Guid iid);
        IntPtr CreateForMonitor(IntPtr monitor, ref Guid iid);
    }

    // ── Win32 ─────────────────────────────────────────────────────────────────

    [DllImport("d3d11.dll", ExactSpelling = true)]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgiDevice, out IntPtr ppDevice);

    [DllImport("api-ms-win-core-winrt-l1-1-0.dll", CallingConvention = CallingConvention.StdCall)]
    private static extern int RoGetActivationFactory(IntPtr classId, ref Guid iid, out IntPtr factory);

    [DllImport("api-ms-win-core-winrt-string-l1-1-0.dll", CallingConvention = CallingConvention.StdCall)]
    private static extern int WindowsCreateString([MarshalAs(UnmanagedType.LPWStr)] string s, int len, out IntPtr hstring);

    [DllImport("api-ms-win-core-winrt-string-l1-1-0.dll", CallingConvention = CallingConvention.StdCall)]
    private static extern int WindowsDeleteString(IntPtr hstring);

    // PrintWindow with PW_RENDERFULLCONTENT forces the target window to render
    // its DirectX surface into an HDC, even when the window is fully occluded.
    [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint nFlags);
    [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr hwnd, out RECT lpRect);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    private const uint PW_RENDERFULLCONTENT = 2;

    private static readonly Guid s_captureItemIid = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");

    // ── Recursos ─────────────────────────────────────────────────────────────

    private SharpDX.Direct3D11.Device? _d3dDevice;
    private IDirect3DDevice?            _winrtDevice;
    private GraphicsCaptureItem?        _captureItem;
    private Direct3D11CaptureFramePool? _framePool;
    private GraphicsCaptureSession?     _session;

    private byte[]?           _latestFrame;
    private readonly object   _frameLock = new();
    private static readonly object s_logLock = new();

    // Fallback: cuando WGC deja de entregar frames (ventana tapada/suspendida),
    // un timer invoca PrintWindow para forzar al proceso a renderizar.
    private IntPtr _captureHwnd;
    private long   _lastWgcFrameTick;    // Environment.TickCount64 del último frame WGC válido
    private int    _fallbackIntervalMs;  // = 1000/fps
    private System.Threading.Timer? _fallbackTimer;
    private int    _fallbackBusy;        // Interlocked flag — evita llamadas PrintWindow concurrentes

    private CaptureRegion _region = new();
    private bool          _disposed;

    public int FrameWidth  => _region.EncodingWidth;
    public int FrameHeight => _region.EncodingHeight;

    public event Action<string>? ErrorOccurred;

    // ── Inicialización ────────────────────────────────────────────────────────

    public void Configure(IntPtr windowHandle, CaptureRegion region, int fps = 30)
    {
        _region             = region;
        _captureHwnd        = windowHandle;
        _fallbackIntervalMs = 1000 / fps;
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
            _winrtDevice!, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, sz);
        _framePool.FrameArrived += OnFrameArrived;
        _session = _framePool.CreateCaptureSession(_captureItem);
        try { _session.IsCursorCaptureEnabled = false; } catch { }
    }

    // ── Control ───────────────────────────────────────────────────────────────

    public void Start()
    {
        _lastWgcFrameTick = Environment.TickCount64;
        _session?.StartCapture();

        // Fallback timer: fires every frame interval.
        // After 3 missed WGC frames it kicks in with PrintWindow.
        _fallbackTimer = new System.Threading.Timer(FallbackTimerCallback, null,
            _fallbackIntervalMs * 3, _fallbackIntervalMs);
    }

    public void Stop()
    {
        _fallbackTimer?.Dispose(); _fallbackTimer = null;
        _session?.Dispose();       _session       = null;
        _framePool?.Dispose();     _framePool     = null;
    }

    public byte[]? CaptureFrame()
    {
        lock (_frameLock) return _latestFrame;
    }

    // ── Fallback: PrintWindow ─────────────────────────────────────────────────

    private void FallbackTimerCallback(object? state)
    {
        // Only fire if WGC has been silent for ≥ 3 frame intervals
        long silenceMs = Environment.TickCount64 - Interlocked.Read(ref _lastWgcFrameTick);
        if (silenceMs < _fallbackIntervalMs * 3) return;

        // Prevent concurrent PrintWindow calls (it's blocking)
        if (Interlocked.CompareExchange(ref _fallbackBusy, 1, 0) != 0) return;
        try { TryPrintWindowCapture(); }
        finally { Interlocked.Exchange(ref _fallbackBusy, 0); }
    }

    private void TryPrintWindowCapture()
    {
        if (_captureHwnd == IntPtr.Zero) return;
        if (IsIconic(_captureHwnd)) return; // minimized — PrintWindow unreliable

        if (!GetClientRect(_captureHwnd, out RECT r)) return;
        int w = r.Right  - r.Left;
        int h = r.Bottom - r.Top;
        if (w < 2 || h < 2) return;

        try
        {
            using var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                IntPtr hdc = g.GetHdc();
                try { PrintWindow(_captureHwnd, hdc, PW_RENDERFULLCONTENT); }
                finally { g.ReleaseHdc(hdc); }
            }

            var data = bmp.LockBits(
                new Rectangle(0, 0, w, h),
                ImageLockMode.ReadOnly,
                PixelFormat.Format32bppArgb);
            try
            {
                byte[]? pixels = CropRegion(data.Scan0, data.Stride, w, h);
                if (pixels != null && !IsBlankFrame(pixels))
                    lock (_frameLock) { _latestFrame = pixels; }
            }
            finally { bmp.UnlockBits(data); }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[PrintWindow] {ex.Message}");
        }
    }

    // ── Llegada de frames WGC ─────────────────────────────────────────────────

    private async void OnFrameArrived(Direct3D11CaptureFramePool sender, object args)
    {
        try
        {
            using var frame = sender.TryGetNextFrame();
            if (frame == null) return;

            using var bitmap = await SoftwareBitmap.CreateCopyFromSurfaceAsync(frame.Surface);
            if (bitmap == null) return;

            SoftwareBitmap bgraSource = bitmap.BitmapPixelFormat == BitmapPixelFormat.Bgra8
                ? bitmap
                : SoftwareBitmap.Convert(bitmap, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);

            using var bmpBuffer = bgraSource.LockBuffer(BitmapBufferAccessMode.Read);
            using var reference = bmpBuffer.CreateReference();

            var plane  = bmpBuffer.GetPlaneDescription(0);
            byte[]? pixels = GetPixelsViaVtable(reference, plane.Stride,
                                                bgraSource.PixelWidth, bgraSource.PixelHeight);

            if (pixels != null && !IsBlankFrame(pixels))
            {
                lock (_frameLock) { _latestFrame = pixels; }
                Interlocked.Exchange(ref _lastWgcFrameTick, Environment.TickCount64);
            }

            if (bgraSource != bitmap) bgraSource.Dispose();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[WGC] {ex.Message}");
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

    // ── Helpers ───────────────────────────────────────────────────────────────

    // CsWinRT wraps every COM pointer returned by Marshal.GetObjectForIUnknown as
    // IInspectable, making a managed cast to IMemoryBufferByteAccess always fail.
    // This method QIs for the raw COM pointer and invokes GetBuffer directly via the
    // IUnknown vtable (slot 3), which is safe and avoids all managed-wrapper issues.
    private unsafe byte[]? GetPixelsViaVtable(
        Windows.Foundation.IMemoryBufferReference reference,
        int stride, int width, int height)
    {
        var guid = new Guid("5B0D3235-4DBA-4D44-865E-8F1D0E4FD04D");
        IntPtr nativeRef = ((WinRT.IWinRTObject)reference).NativeObject.ThisPtr;
        int hr = Marshal.QueryInterface(nativeRef, ref guid, out IntPtr comPtr);
        if (hr != 0 || comPtr == IntPtr.Zero) return null;
        try
        {
            void** vtbl = *(void***)comPtr.ToPointer();
            // vtbl[3] = GetBuffer(BYTE** value, UINT32* capacity) : HRESULT
            var getBuffer = (delegate* unmanaged[Stdcall]<nint, byte**, uint*, int>)vtbl[3];
            byte* pixels = null;
            uint  cap    = 0;
            if (getBuffer(comPtr, &pixels, &cap) != 0) return null;
            return CropRegion((IntPtr)pixels, stride, width, height);
        }
        finally { Marshal.Release(comPtr); }
    }

    // Returns true if all sampled pixels are pure gray (R≈G≈B), indicating
    // a blank DWM surface rather than real window content.
    private static bool IsBlankFrame(byte[] pixels)
    {
        if (pixels.Length < 16) return false;
        int step = Math.Max(4, (pixels.Length / 4 / 32) * 4);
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
        byte*  src    = (byte*)dataPtr.ToPointer();

        fixed (byte* dst = result)
            for (int y = 0; y < cropH; y++)
                System.Buffer.MemoryCopy(
                    src + (cropY + y) * rowPitch + cropX * 4,
                    dst + y * cropW * 4,
                    cropW * 4, cropW * 4);

        return result;
    }

    // ── Dispose ───────────────────────────────────────────────────────────────

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
        _d3dDevice?.Dispose();
    }
}

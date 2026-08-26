using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;
using CursaraRecorder.Models;
using Device   = SharpDX.Direct3D11.Device;
using MapMode  = SharpDX.Direct3D11.MapMode;
using MapFlags = SharpDX.Direct3D11.MapFlags;

namespace CursaraRecorder.Services;

/// <summary>
/// Captures a window using Windows Graphics Capture + D3D11 staging texture.
///
/// Architecture:
///   WGC FrameArrived (sync, no async)
///     → IDirect3DDxgiInterfaceAccess::GetInterface → ID3D11Texture2D
///     → DeviceContext.CopyResource → staging texture   (GPU→GPU, same device)
///     → DeviceContext.MapSubresource                   (CPU waits for GPU sync)
///     → CropRegion → _latestFrame
///
/// Why not SoftwareBitmap.CreateCopyFromSurfaceAsync:
///   The async await inside FrameArrived holds the frame pool buffer for an entire
///   frame interval. With 2 pool buffers at 60 fps, a third arriving frame has no
///   free buffer and is silently dropped. This causes the "freezes when occluded"
///   symptom — WGC delivers frames but they never reach _latestFrame.
///
/// Minimized windows: WGC stops delivering frames (Windows limitation).
/// The last captured frame is held frozen. This is the correct behavior.
/// </summary>
public sealed class WgcCaptureService : IDisposable
{
    // ── COM: IGraphicsCaptureItemInterop ──────────────────────────────────────
    [ComImport, Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IGraphicsCaptureItemInterop
    {
        IntPtr CreateForWindow(IntPtr window, ref Guid iid);
        IntPtr CreateForMonitor(IntPtr monitor, ref Guid iid);
    }

    // ── WinRT bootstrap ───────────────────────────────────────────────────────
    [DllImport("d3d11.dll", ExactSpelling = true)]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgiDevice, out IntPtr ppDevice);

    [DllImport("api-ms-win-core-winrt-l1-1-0.dll", CallingConvention = CallingConvention.StdCall)]
    private static extern int RoGetActivationFactory(IntPtr classId, ref Guid iid, out IntPtr factory);

    [DllImport("api-ms-win-core-winrt-string-l1-1-0.dll", CallingConvention = CallingConvention.StdCall)]
    private static extern int WindowsCreateString([MarshalAs(UnmanagedType.LPWStr)] string s, int len, out IntPtr hstr);

    [DllImport("api-ms-win-core-winrt-string-l1-1-0.dll", CallingConvention = CallingConvention.StdCall)]
    private static extern int WindowsDeleteString(IntPtr hstr);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hwnd);

    // GUIDs
    private static readonly Guid s_captureItemIid = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
    // IDirect3DDxgiInterfaceAccess — bridges WinRT IDirect3DSurface to COM DXGI/D3D11
    private static readonly Guid s_dxgiAccessGuid  = new("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1");
    // ID3D11Texture2D
    private static readonly Guid s_tex2dGuid        = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");

    // ── D3D11 resources ───────────────────────────────────────────────────────
    private Device?         _d3dDevice;
    private DeviceContext?  _d3dContext;
    private IDirect3DDevice? _winrtDevice;
    private Texture2D?      _stagingTexture;
    private readonly object _d3dLock = new();   // serialize immediate-context access

    // ── WGC objects ───────────────────────────────────────────────────────────
    private GraphicsCaptureItem?        _captureItem;
    private Direct3D11CaptureFramePool? _framePool;
    private GraphicsCaptureSession?     _session;

    // ── Frame state ───────────────────────────────────────────────────────────
    private byte[]?         _latestFrame;
    private readonly object _frameLock = new();

    // ── Diagnostics ───────────────────────────────────────────────────────────
    private long _lastFrameTick;
    private int  _droppedFrames;
    private int  _totalFrames;

    public long LastFrameTick   => Interlocked.Read(ref _lastFrameTick);
    public int  DroppedFrames   => _droppedFrames;
    public int  TotalFrames     => _totalFrames;
    public bool IsWindowMinimized => _captureHwnd != IntPtr.Zero && IsIconic(_captureHwnd);

    private IntPtr _captureHwnd;
    private CaptureRegion _region = new();
    private bool _disposed;

    public int FrameWidth  => _region.EncodingWidth;
    public int FrameHeight => _region.EncodingHeight;

    public event Action<string>? ErrorOccurred;

    // ── Init ──────────────────────────────────────────────────────────────────

    public void Configure(IntPtr windowHandle, CaptureRegion region, int fps = 30)
    {
        _region      = region;
        _captureHwnd = windowHandle;
        InitD3D();
        InitCapture(windowHandle);
    }

    private void InitD3D()
    {
        _d3dDevice = new Device(SharpDX.Direct3D.DriverType.Hardware,
                                DeviceCreationFlags.BgraSupport);
        _d3dContext = _d3dDevice.ImmediateContext;

        using var dxgi = _d3dDevice.QueryInterface<SharpDX.DXGI.Device>();
        int hr = CreateDirect3D11DeviceFromDXGIDevice(dxgi.NativePointer, out IntPtr ptr);
        if (hr != 0) throw new Exception($"CreateDirect3D11DeviceFromDXGIDevice failed 0x{hr:X8}");
        _winrtDevice = MarshalInterface<IDirect3DDevice>.FromAbi(ptr);
        Marshal.Release(ptr);
    }

    private void InitCapture(IntPtr hwnd)
    {
        // Obtain GraphicsCaptureItem from the HWND via the interop factory
        const string cls = "Windows.Graphics.Capture.GraphicsCaptureItem";
        WindowsCreateString(cls, cls.Length, out IntPtr hstr);
        var factoryIid = typeof(IGraphicsCaptureItemInterop).GUID;
        int hr = RoGetActivationFactory(hstr, ref factoryIid, out IntPtr factoryPtr);
        WindowsDeleteString(hstr);
        if (hr != 0) throw new Exception($"RoGetActivationFactory failed 0x{hr:X8}");

        var factory = (IGraphicsCaptureItemInterop)Marshal.GetObjectForIUnknown(factoryPtr);
        Marshal.Release(factoryPtr);

        var iid     = s_captureItemIid;
        IntPtr itemPtr = factory.CreateForWindow(hwnd, ref iid);
        _captureItem   = MarshalInterface<GraphicsCaptureItem>.FromAbi(itemPtr);
        Marshal.Release(itemPtr);

        var sz = _captureItem.Size;
        RecreateStaging(sz.Width, sz.Height);

        // 3 buffers: enough headroom so that the CPU-side Map latency (~2-5 ms) never
        // starves the pool while the next frame is being delivered by WGC.
        _framePool = Direct3D11CaptureFramePool.CreateFreeThreaded(
            _winrtDevice!, DirectXPixelFormat.B8G8R8A8UIntNormalized, 3, sz);
        _framePool.FrameArrived += OnFrameArrived;
        _session = _framePool.CreateCaptureSession(_captureItem);
        try { _session.IsCursorCaptureEnabled = false; } catch { }
    }

    private void RecreateStaging(int w, int h)
    {
        lock (_d3dLock)
        {
            _stagingTexture?.Dispose();
            _stagingTexture = new Texture2D(_d3dDevice!, new Texture2DDescription
            {
                Width             = w,
                Height            = h,
                MipLevels         = 1,
                ArraySize         = 1,
                Format            = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage             = ResourceUsage.Staging,
                BindFlags         = BindFlags.None,
                CpuAccessFlags    = CpuAccessFlags.Read,
                OptionFlags       = ResourceOptionFlags.None,
            });
        }
    }

    // ── Control ───────────────────────────────────────────────────────────────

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

    // ── Frame handler (fully synchronous — no async, no await) ────────────────

    private void OnFrameArrived(Direct3D11CaptureFramePool sender, object args)
    {
        using var frame = sender.TryGetNextFrame();
        if (frame == null)
        {
            Interlocked.Increment(ref _droppedFrames);
            return;
        }

        Interlocked.Increment(ref _totalFrames);

        lock (_d3dLock)
        {
            try
            {
                if (_stagingTexture == null || _d3dContext == null) return;

                // Get the underlying ID3D11Texture2D from the WinRT IDirect3DSurface.
                // IDirect3DDxgiInterfaceAccess bridges between WinRT and COM DXGI/D3D11.
                // We must go through its vtable because CsWinRT intercepts GetObjectForIUnknown
                // and wraps everything as IInspectable, making a direct COM cast impossible.
                using var srcTex = GetD3D11Texture(frame.Surface);
                if (srcTex == null)
                {
                    Interlocked.Increment(ref _droppedFrames);
                    return;
                }

                var srcDesc = srcTex.Description;
                var stDesc  = _stagingTexture.Description;

                // Recreate staging texture if the capture window was resized
                if (stDesc.Width != srcDesc.Width || stDesc.Height != srcDesc.Height)
                {
                    _stagingTexture.Dispose();
                    _stagingTexture = new Texture2D(_d3dDevice!, new Texture2DDescription
                    {
                        Width             = srcDesc.Width,
                        Height            = srcDesc.Height,
                        MipLevels         = 1,
                        ArraySize         = 1,
                        Format            = Format.B8G8R8A8_UNorm,
                        SampleDescription = new SampleDescription(1, 0),
                        Usage             = ResourceUsage.Staging,
                        BindFlags         = BindFlags.None,
                        CpuAccessFlags    = CpuAccessFlags.Read,
                        OptionFlags       = ResourceOptionFlags.None,
                    });
                }

                // GPU→GPU copy (srcTex and _stagingTexture are on the same D3D11 device)
                _d3dContext.CopyResource(_stagingTexture, srcTex);

                // Flush ensures the CopyResource command is submitted to the GPU driver
                // before MapSubresource tries to read the result.
                _d3dContext.Flush();

                // GPU→CPU: blocks until the GPU finishes the copy into the staging texture.
                var mapped = _d3dContext.MapSubresource(
                    _stagingTexture, 0, MapMode.Read, MapFlags.None);
                try
                {
                    byte[]? pixels = CropRegion(
                        mapped.DataPointer, mapped.RowPitch,
                        srcDesc.Width, srcDesc.Height);
                    if (pixels != null)
                    {
                        lock (_frameLock) { _latestFrame = pixels; }
                        Interlocked.Exchange(ref _lastFrameTick, Environment.TickCount64);
                    }
                }
                finally
                {
                    _d3dContext.UnmapSubresource(_stagingTexture, 0);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[WGC] frame {_totalFrames}: {ex.Message}");
                Interlocked.Increment(ref _droppedFrames);
                try
                {
                    System.IO.File.AppendAllText(
                        System.IO.Path.Combine(System.IO.Path.GetTempPath(), "CursaraRecorder_wgc.log"),
                        $"[frame {_totalFrames}] {ex}\n");
                }
                catch { }
            }
        }
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Extracts the underlying ID3D11Texture2D from a WinRT IDirect3DSurface via
    /// IDirect3DDxgiInterfaceAccess (GUID A9B3D012-...).  Both interfaces must be
    /// accessed through native vtable calls because CsWinRT's ComWrappers intercepts
    /// Marshal.GetObjectForIUnknown and returns IInspectable proxies that cannot be
    /// cast to COM-only interfaces.
    /// </summary>
    private unsafe Texture2D? GetD3D11Texture(IDirect3DSurface surface)
    {
        IntPtr surfacePtr = ((IWinRTObject)surface).NativeObject.ThisPtr;

        var dxgiGuid = s_dxgiAccessGuid;
        int hr = Marshal.QueryInterface(surfacePtr, ref dxgiGuid, out IntPtr dxgiAccess);
        if (hr != 0 || dxgiAccess == IntPtr.Zero) return null;

        try
        {
            // IDirect3DDxgiInterfaceAccess vtable:
            //   [0] QueryInterface  [1] AddRef  [2] Release
            //   [3] GetInterface(REFIID riid, void** ppv) -> HRESULT
            void** vtbl = *(void***)dxgiAccess;
            var getInterface = (delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)vtbl[3];

            var  tex2dGuid = s_tex2dGuid;
            nint tex2dPtr  = 0;
            hr = getInterface(dxgiAccess, &tex2dGuid, &tex2dPtr);
            if (hr != 0 || tex2dPtr == 0) return null;

            // SharpDX Texture2D ctor AddRef's the pointer.
            // GetInterface also AddRef'd — release that extra ref immediately.
            var tex = new Texture2D(tex2dPtr);
            Marshal.Release((IntPtr)tex2dPtr);
            return tex;
        }
        finally
        {
            Marshal.Release(dxgiAccess);
        }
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
        lock (_d3dLock)
        {
            _stagingTexture?.Dispose();
            _d3dContext?.Dispose();
        }
        _d3dDevice?.Dispose();
    }
}

using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using CursaraRecorder.Models;

namespace CursaraRecorder.Services;

/// <summary>
/// Captura una región de una ventana usando PrintWindow con PW_RENDERFULLCONTENT.
/// Funciona con contenido GPU (Chrome, Edge, etc.) y ventanas parcialmente tapadas.
/// Limitación conocida: no captura ventanas minimizadas (devuelve null).
/// </summary>
public sealed class ScreenCaptureService : IDisposable
{
    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool PrintWindow(IntPtr hWnd, IntPtr hdcBlt, uint nFlags);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
        public int Width => Right - Left;
        public int Height => Bottom - Top;
    }

    // Captura el contenido renderizado por DWM, incluyendo contenido DirectX/GPU
    private const uint PW_RENDERFULLCONTENT = 0x00000002;

    private IntPtr _windowHandle;
    private CaptureRegion _region = new();

    // Reutilizar bitmaps entre frames para minimizar presión en GC
    private Bitmap? _windowBmp;
    private Bitmap? _croppedBmp;
    private int _cachedWinW = -1, _cachedWinH = -1;
    private int _cachedCropW = -1, _cachedCropH = -1;

    public int FrameWidth => _region.EncodingWidth;
    public int FrameHeight => _region.EncodingHeight;

    public void Configure(IntPtr windowHandle, CaptureRegion region)
    {
        _windowHandle = windowHandle;
        _region = region;
        InvalidateCache();
    }

    private void InvalidateCache()
    {
        _windowBmp?.Dispose(); _windowBmp = null;
        _croppedBmp?.Dispose(); _croppedBmp = null;
        _cachedWinW = _cachedWinH = _cachedCropW = _cachedCropH = -1;
    }

    /// <summary>
    /// Captura un frame de la región configurada.
    /// Devuelve bytes BGRA (4 bytes/píxel, row-major) o null si la ventana no es válida.
    /// </summary>
    public byte[]? CaptureFrame()
    {
        if (_windowHandle == IntPtr.Zero || !IsWindow(_windowHandle))
            return null;

        if (IsIconic(_windowHandle))
            return null; // ventana minimizada: PrintWindow no entrega frames

        if (!GetWindowRect(_windowHandle, out RECT rect))
            return null;

        int winW = rect.Width;
        int winH = rect.Height;
        if (winW <= 0 || winH <= 0) return null;

        // Calcular región de recorte dentro de la ventana
        int cropX = Math.Clamp(_region.X, 0, winW - 2);
        int cropY = Math.Clamp(_region.Y, 0, winH - 2);
        int cropW = Math.Clamp(_region.EncodingWidth, 2, winW - cropX);
        int cropH = Math.Clamp(_region.EncodingHeight, 2, winH - cropY);
        if (cropW % 2 != 0) cropW--;
        if (cropH % 2 != 0) cropH--;
        if (cropW < 2 || cropH < 2) return null;

        // Reusar o recrear bitmap de la ventana completa
        if (_windowBmp == null || _cachedWinW != winW || _cachedWinH != winH)
        {
            _windowBmp?.Dispose();
            _windowBmp = new Bitmap(winW, winH, PixelFormat.Format32bppArgb);
            _cachedWinW = winW;
            _cachedWinH = winH;
        }

        // Reusar o recrear bitmap de la región recortada
        if (_croppedBmp == null || _cachedCropW != cropW || _cachedCropH != cropH)
        {
            _croppedBmp?.Dispose();
            _croppedBmp = new Bitmap(cropW, cropH, PixelFormat.Format32bppArgb);
            _cachedCropW = cropW;
            _cachedCropH = cropH;
        }

        // Capturar ventana completa via PrintWindow
        using (var g = Graphics.FromImage(_windowBmp))
        {
            g.Clear(Color.Black);
            IntPtr hdc = g.GetHdc();
            try { PrintWindow(_windowHandle, hdc, PW_RENDERFULLCONTENT); }
            finally { g.ReleaseHdc(hdc); }
        }

        // Copiar sólo la región seleccionada al bitmap de salida
        using (var g = Graphics.FromImage(_croppedBmp))
        {
            g.DrawImage(_windowBmp,
                new Rectangle(0, 0, cropW, cropH),
                new Rectangle(cropX, cropY, cropW, cropH),
                GraphicsUnit.Pixel);
        }

        // Extraer bytes BGRA sin padding de stride
        var bmpData = _croppedBmp.LockBits(
            new Rectangle(0, 0, cropW, cropH),
            ImageLockMode.ReadOnly,
            PixelFormat.Format32bppArgb);

        try
        {
            byte[] result = new byte[cropW * 4 * cropH];
            int stride = bmpData.Stride;

            if (stride == cropW * 4)
            {
                Marshal.Copy(bmpData.Scan0, result, 0, result.Length);
            }
            else
            {
                for (int row = 0; row < cropH; row++)
                {
                    Marshal.Copy(
                        IntPtr.Add(bmpData.Scan0, row * stride),
                        result, row * cropW * 4, cropW * 4);
                }
            }

            return result;
        }
        finally
        {
            _croppedBmp.UnlockBits(bmpData);
        }
    }

    /// <summary>
    /// Captura toda la ventana para mostrar como referencia en el selector de región.
    /// El llamador es responsable de hacer Dispose() al bitmap devuelto.
    /// </summary>
    public static Bitmap? CaptureWindowPreview(IntPtr windowHandle)
    {
        if (windowHandle == IntPtr.Zero) return null;
        if (!GetWindowRect(windowHandle, out RECT rect)) return null;

        int w = rect.Width, h = rect.Height;
        if (w <= 0 || h <= 0) return null;

        var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.Clear(Color.Black);
        IntPtr hdc = g.GetHdc();
        try { PrintWindow(windowHandle, hdc, PW_RENDERFULLCONTENT); }
        finally { g.ReleaseHdc(hdc); }

        return bmp;
    }

    public void Dispose()
    {
        _windowBmp?.Dispose();
        _croppedBmp?.Dispose();
    }
}

using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CursaraRecorder.Models;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;

namespace CursaraRecorder.Views;

/// <summary>
/// Overlay posicionado sobre la ventana capturada.
/// El usuario arrastra para seleccionar un rectángulo.
/// Las coordenadas devueltas son en píxeles físicos del bitmap capturado.
/// </summary>
public partial class RegionSelectorWindow : Window
{
    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    // ── Estado ───────────────────────────────────────────────────────────────
    private System.Windows.Point _dragStart;
    private bool _isDragging;

    // Relación píxeles físicos / DIPs (canvas WPF).
    // Necesario para convertir coordenadas del canvas a píxeles reales del bitmap.
    private double _scaleX = 1.0, _scaleY = 1.0;

    private int _selX, _selY, _selW, _selH;

    private readonly Bitmap _bitmap;
    private readonly WindowInfo _target;

    public CaptureRegion? SelectedRegion { get; private set; }

    public RegionSelectorWindow(Bitmap windowBitmap, WindowInfo target)
    {
        _bitmap = windowBitmap;
        _target = target;
        InitializeComponent();
        Loaded += OnLoaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        // Obtener escala DPI del monitor donde se muestra esta ventana
        var ps = PresentationSource.FromVisual(this);
        double dpiScaleX = ps?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
        double dpiScaleY = ps?.CompositionTarget?.TransformToDevice.M22 ?? 1.0;

        // Posicionar la ventana exactamente sobre la ventana objetivo
        if (GetWindowRect(_target.Handle, out RECT r))
        {
            // GetWindowRect devuelve píxeles físicos; convertir a DIPs para WPF
            Left   = r.Left   / dpiScaleX;
            Top    = r.Top    / dpiScaleY;
            Width  = (r.Right  - r.Left) / dpiScaleX;
            Height = (r.Bottom - r.Top)  / dpiScaleY;
        }
        else
        {
            var scr = System.Windows.Forms.Screen.PrimaryScreen;
            if (scr != null)
            {
                Left = 0; Top = 0;
                Width  = scr.Bounds.Width  / dpiScaleX;
                Height = scr.Bounds.Height / dpiScaleY;
            }
        }

        // El bitmap tiene bitmapW × bitmapH píxeles físicos.
        // El canvas WPF tiene Width × Height DIPs.
        // scaleX convierte DIP → píxel físico.
        _scaleX = _bitmap.Width  / Width;
        _scaleY = _bitmap.Height / Height;

        // Mostrar el bitmap en el Image (que se estira con Stretch="Fill")
        WindowImage.Source = BitmapToBitmapSource(_bitmap);
    }

    // ── Mouse ────────────────────────────────────────────────────────────────

    private void Canvas_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;
        _isDragging = true;
        _dragStart  = e.GetPosition(SelectionCanvas);
        SelectionCanvas.CaptureMouse();

        Canvas.SetLeft(SelectionRect, _dragStart.X);
        Canvas.SetTop(SelectionRect,  _dragStart.Y);
        SelectionRect.Width      = 0;
        SelectionRect.Height     = 0;
        SelectionRect.Visibility = Visibility.Visible;
        DimBadge.Visibility      = Visibility.Collapsed;
        ConfirmBtn.IsEnabled     = false;
    }

    private void Canvas_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_isDragging) return;

        var pos = e.GetPosition(SelectionCanvas);
        double x = Math.Min(_dragStart.X, pos.X);
        double y = Math.Min(_dragStart.Y, pos.Y);
        double w = Math.Abs(pos.X - _dragStart.X);
        double h = Math.Abs(pos.Y - _dragStart.Y);

        Canvas.SetLeft(SelectionRect, x);
        Canvas.SetTop(SelectionRect,  y);
        SelectionRect.Width  = w;
        SelectionRect.Height = h;

        // Etiqueta con dimensiones en píxeles físicos
        if (w > 40 && h > 20)
        {
            int pw = (int)(w * _scaleX);
            int ph = (int)(h * _scaleY);
            DimLabel.Text = $"{pw} x {ph} px";
            Canvas.SetLeft(DimBadge, x);
            Canvas.SetTop(DimBadge,  Math.Max(2, y - 28));
            DimBadge.Visibility = Visibility.Visible;
        }
        else
        {
            DimBadge.Visibility = Visibility.Collapsed;
        }
    }

    private void Canvas_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDragging) return;
        _isDragging = false;
        SelectionCanvas.ReleaseMouseCapture();

        double w = SelectionRect.Width;
        double h = SelectionRect.Height;

        if (w < 4 || h < 4)
        {
            SelectionRect.Visibility = Visibility.Collapsed;
            DimBadge.Visibility      = Visibility.Collapsed;
            ConfirmBtn.IsEnabled     = false;
            return;
        }

        double left = Canvas.GetLeft(SelectionRect);
        double top  = Canvas.GetTop(SelectionRect);

        // Convertir DIPs → píxeles físicos del bitmap
        _selX = Math.Max(0, (int)(left * _scaleX));
        _selY = Math.Max(0, (int)(top  * _scaleY));
        _selW = (int)(w * _scaleX);
        _selH = (int)(h * _scaleY);

        ConfirmBtn.IsEnabled = true;
    }

    protected override void OnMouseDoubleClick(MouseButtonEventArgs e)
    {
        base.OnMouseDoubleClick(e);
        if (ConfirmBtn.IsEnabled) Confirm();
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape: DialogResult = false; Close(); break;
            case Key.Enter when ConfirmBtn.IsEnabled: Confirm(); break;
        }
    }

    private void Confirm_Click(object sender, RoutedEventArgs e) => Confirm();
    private void Cancel_Click(object sender, RoutedEventArgs e)  { DialogResult = false; Close(); }

    private void Confirm()
    {
        if (_selW < 4 || _selH < 4) return;
        SelectedRegion = new CaptureRegion { X = _selX, Y = _selY, Width = _selW, Height = _selH };
        DialogResult = true;
        Close();
    }

    private static BitmapSource BitmapToBitmapSource(Bitmap bmp)
    {
        var bd = bmp.LockBits(
            new System.Drawing.Rectangle(0, 0, bmp.Width, bmp.Height),
            System.Drawing.Imaging.ImageLockMode.ReadOnly,
            System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        try
        {
            return BitmapSource.Create(
                bmp.Width, bmp.Height, 96, 96,
                PixelFormats.Bgra32, null,
                bd.Scan0, bd.Stride * bmp.Height, bd.Stride);
        }
        finally { bmp.UnlockBits(bd); }
    }
}

using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using CursaraRecorder.Models;
using CursaraRecorder.Services;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;

namespace CursaraRecorder.Views;

public partial class MainWindow : Window
{
    // Estado interno (Phase 1: sin ViewModel pesado, manejamos directo)
    private readonly RecordingManager _manager = new();
    private WindowInfo? _selectedWindow;
    private CaptureRegion? _region;
    private int _fps = 30;
    private int _crf = 23;
    private TimeSpan? _maxDuration;
    private string _outputFolder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "Cursara");
    private string _filePrefix = "Cursara";

    public MainWindow()
    {
        InitializeComponent();

        OutputFolderBox.Text = _outputFolder;
        FilePrefixBox.Text = _filePrefix;

        _manager.ElapsedTick += t =>
            Dispatcher.Invoke(() =>
            {
                ElapsedLabel.Text = t.ToString(@"hh\:mm\:ss");
            });

        _manager.RecordingStopped += path =>
            Dispatcher.Invoke(() =>
            {
                SetRecordingState(RecordingState.Idle);
                ElapsedLabel.Text = "00:00:00";
                MessageBox.Show(
                    $"Grabación guardada en:\n{path}",
                    "Grabación completada",
                    MessageBoxButton.OK, MessageBoxImage.Information);
            });

        _manager.ErrorOccurred += msg =>
            Dispatcher.Invoke(() =>
                MessageBox.Show(msg, "Advertencia", MessageBoxButton.OK, MessageBoxImage.Warning));
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        if (!FfmpegEncoderService.IsFfmpegAvailable())
        {
            MessageBox.Show(
                "ffmpeg.exe no encontrado.\n\n" +
                "Opciones:\n" +
                "1. Descarga ffmpeg desde https://www.gyan.dev/ffmpeg/builds/\n" +
                "   y copia ffmpeg.exe junto a este ejecutable.\n" +
                "2. Instálalo y agrégalo al PATH del sistema.\n\n" +
                "La grabación no funcionará sin FFmpeg.",
                "FFmpeg requerido",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        LoadWindows();
    }

    // ── Lista de ventanas ────────────────────────────────────────────────────

    private void LoadWindows()
    {
        var current = _selectedWindow?.Handle;
        WindowCombo.Items.Clear();
        foreach (var w in WindowEnumerator.GetWindows())
            WindowCombo.Items.Add(w);

        if (current != IntPtr.Zero)
            foreach (WindowInfo w in WindowCombo.Items)
                if (w.Handle == current) { WindowCombo.SelectedItem = w; break; }
    }

    private void RefreshWindows_Click(object sender, RoutedEventArgs e) => LoadWindows();

    private void WindowCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _selectedWindow = WindowCombo.SelectedItem as WindowInfo;
        _region = null;
        RegionLabel.Text = "Sin seleccionar";
        UpdateButtons();
    }

    // ── Selección de región ──────────────────────────────────────────────────

    // PrintWindow puede bloquear el hilo UI varios segundos en ventanas con GPU/DirectX.
    // Se ejecuta en background y sólo abre el selector cuando el bitmap ya está listo.
    private async void SelectRegion_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedWindow == null) return;

        SelectRegionBtn.IsEnabled = false;
        SelectRegionBtn.Content = "Capturando...";

        System.Drawing.Bitmap? preview = null;
        try
        {
            var handle = _selectedWindow.Handle;
            preview = await Task.Run(() => ScreenCaptureService.CaptureWindowPreview(handle));
        }
        finally
        {
            SelectRegionBtn.Content = "Seleccionar region";
            SelectRegionBtn.IsEnabled = _selectedWindow != null
                                        && _manager.State == RecordingState.Idle;
        }

        if (preview == null)
        {
            MessageBox.Show(
                "No se pudo capturar la ventana seleccionada.\n" +
                "Asegurate de que no esta minimizada.",
                "Error", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        using (preview)
        {
            var selector = new RegionSelectorWindow(preview, _selectedWindow);
            selector.Owner = this;

            if (selector.ShowDialog() == true && selector.SelectedRegion != null)
            {
                _region = selector.SelectedRegion;
                RegionLabel.Text = _region.ToString();
                UpdateButtons();
            }
        }
    }

    // ── ComboBoxes ───────────────────────────────────────────────────────────

    private void FpsCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (FpsCombo.SelectedItem is ComboBoxItem item &&
            item.Tag is string tag && int.TryParse(tag, out int fps))
            _fps = fps;
    }

    private void CrfCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CrfCombo.SelectedItem is ComboBoxItem item &&
            item.Tag is string tag && int.TryParse(tag, out int crf))
            _crf = crf;
    }

    private void DurationPreset_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // Este handler puede dispararse durante InitializeComponent() antes de que
        // DurationCustom esté creado — guardamos contra null.
        if (DurationPreset?.SelectedItem is not ComboBoxItem item) return;
        if (DurationCustom == null) return;

        string? tag = item.Tag as string;

        if (tag == "custom")
        {
            DurationCustom.IsEnabled = true;
            DurationCustom.Focus();
            DurationCustom.SelectAll();
            _maxDuration = ParseDuration(DurationCustom.Text);
        }
        else
        {
            DurationCustom.IsEnabled = false;
            _maxDuration = string.IsNullOrEmpty(tag) ? null : ParseDuration(tag);
        }
    }

    private void DurationCustom_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (DurationPreset.SelectedItem is ComboBoxItem ci && ci.Tag as string == "custom")
            _maxDuration = ParseDuration(DurationCustom.Text);
    }

    // ── Carpeta y prefijo ────────────────────────────────────────────────────

    private void OutputFolderBox_TextChanged(object sender, TextChangedEventArgs e)
        => _outputFolder = OutputFolderBox.Text.Trim();

    private void FilePrefixBox_TextChanged(object sender, TextChangedEventArgs e)
        => _filePrefix = FilePrefixBox.Text.Trim();

    private void BrowseFolder_Click(object sender, RoutedEventArgs e)
    {
        using var dialog = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "Carpeta de salida para grabaciones",
            SelectedPath = _outputFolder,
            ShowNewFolderButton = true
        };

        if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK)
        {
            _outputFolder = dialog.SelectedPath;
            OutputFolderBox.Text = _outputFolder;
        }
    }

    // ── Grabación ────────────────────────────────────────────────────────────

    private void Record_Click(object sender, RoutedEventArgs e)
    {
        if (_manager.State is RecordingState.Recording or RecordingState.Paused)
        {
            _manager.Stop();
            SetRecordingState(RecordingState.Stopping);
            return;
        }

        if (_selectedWindow == null || _region?.IsValid != true) return;

        var settings = new RecordingSettings
        {
            Fps = _fps,
            Crf = _crf,
            OutputFolder = _outputFolder,
            FileNamePrefix = string.IsNullOrWhiteSpace(_filePrefix) ? "Cursara" : _filePrefix,
            MaxDuration = _maxDuration
        };

        try
        {
            _manager.Start(_selectedWindow, _region, settings);
            SetRecordingState(RecordingState.Recording);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"No se pudo iniciar la grabación:\n{ex.Message}",
                "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void Pause_Click(object sender, RoutedEventArgs e)
    {
        _manager.Pause();
        SetRecordingState(RecordingState.Paused);
    }

    private void Resume_Click(object sender, RoutedEventArgs e)
    {
        _manager.Resume();
        SetRecordingState(RecordingState.Recording);
    }

    // ── UI helpers ───────────────────────────────────────────────────────────

    private void SetRecordingState(RecordingState state)
    {
        bool idle = state == RecordingState.Idle;
        bool recording = state == RecordingState.Recording;
        bool paused = state == RecordingState.Paused;
        bool stopping = state == RecordingState.Stopping;

        // Banner superior
        RecBanner.Visibility = (recording || paused) ? Visibility.Visible : Visibility.Collapsed;
        StatusLabel.Text = recording ? "🔴 REC" : (paused ? "⏸ PAUSADO" : "");

        // Botones
        RecordBtn.IsEnabled = (idle && _region?.IsValid == true && _selectedWindow != null)
                              || recording || paused;
        RecordBtn.Content = (recording || paused) ? "⬛  DETENER"
                           : stopping ? "Deteniendo..."
                           : "⏺  INICIAR GRABACION";
        PauseBtn.IsEnabled = recording;
        ResumeBtn.IsEnabled = paused;

        // Controles de configuración: sólo activos cuando idle
        WindowCombo.IsEnabled = idle;
        SelectRegionBtn.IsEnabled = idle && _selectedWindow != null;
        FpsCombo.IsEnabled = idle;
        CrfCombo.IsEnabled = idle;
        DurationPreset.IsEnabled = idle;
        if (DurationPreset.SelectedItem is ComboBoxItem ci && ci.Tag as string == "custom")
            DurationCustom.IsEnabled = idle;
        OutputFolderBox.IsEnabled = idle;
        FilePrefixBox.IsEnabled = idle;
    }

    private void UpdateButtons()
    {
        SelectRegionBtn.IsEnabled = _selectedWindow != null
                                    && _manager.State == RecordingState.Idle;
        RecordBtn.IsEnabled = _selectedWindow != null
                              && _region?.IsValid == true
                              && _manager.State == RecordingState.Idle;
    }

    private static TimeSpan? ParseDuration(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        text = text.Trim();
        if (TimeSpan.TryParseExact(text, @"hh\:mm\:ss", null, out var ts) && ts > TimeSpan.Zero)
            return ts;
        if (TimeSpan.TryParseExact(text, @"mm\:ss", null, out ts) && ts > TimeSpan.Zero)
            return ts;
        return null;
    }

    protected override void OnClosed(EventArgs e)
    {
        _manager.Dispose();
        base.OnClosed(e);
    }
}

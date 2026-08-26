using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using CursaraRecorder.Models;

namespace CursaraRecorder.Services;

public enum RecordingState { Idle, Recording, Paused, Stopping }

public sealed class RecordingManager : IDisposable
{
    private readonly WgcCaptureService _capture = new();
    private readonly FfmpegEncoderService _encoder = new();

    private CancellationTokenSource? _cts;
    private Task? _captureTask;
    private readonly Stopwatch _elapsed = new();

    public RecordingState State { get; private set; } = RecordingState.Idle;
    public TimeSpan Elapsed => _elapsed.Elapsed;
    public string? OutputFilePath { get; private set; }

    // Eventos para que la UI se actualice
    public event Action<TimeSpan>? ElapsedTick;   // cada ~500 ms
    public event Action<string>? RecordingStopped; // string = ruta del archivo
    public event Action<string>? ErrorOccurred;

    public void Start(WindowInfo window, CaptureRegion region, RecordingSettings settings)
    {
        if (State != RecordingState.Idle)
            throw new InvalidOperationException("La grabación ya está activa.");

        _capture.Configure(window.Handle, region, settings.Fps);
        _capture.ErrorOccurred += msg => ErrorOccurred?.Invoke(msg);
        _capture.Start();                                 // inicia WGC

        OutputFilePath = settings.BuildOutputPath();
        _encoder.Start(OutputFilePath,
            _capture.FrameWidth,
            _capture.FrameHeight,
            settings.Fps,
            settings.Crf);

        State = RecordingState.Recording;
        _elapsed.Restart();

        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        int frameIntervalMs = 1000 / settings.Fps;
        TimeSpan? maxDuration = settings.MaxDuration;

        _captureTask = Task.Run(async () =>
        {
            try
            {
                var tickTimer = Stopwatch.StartNew();

                while (!token.IsCancellationRequested)
                {
                    var sw = Stopwatch.StartNew();

                    if (State == RecordingState.Recording)
                    {
                        byte[]? frame = _capture.CaptureFrame();
                        if (frame != null)
                            _encoder.WriteFrame(frame);
                        // null = WGC aún no entregó el primer frame, es normal al inicio
                    }

                    // Notificar tiempo cada ~500ms
                    if (tickTimer.ElapsedMilliseconds >= 500)
                    {
                        tickTimer.Restart();
                        ElapsedTick?.Invoke(_elapsed.Elapsed);

                        // Comprobar duración máxima
                        if (maxDuration.HasValue && _elapsed.Elapsed >= maxDuration.Value)
                        {
                            _ = Task.Run(() => StopInternal(fromTimer: true));
                            break;
                        }
                    }

                    // Control de timing para mantener FPS
                    int spent = (int)sw.ElapsedMilliseconds;
                    int sleepMs = frameIntervalMs - spent;
                    if (sleepMs > 0)
                        await Task.Delay(sleepMs, token);
                }
            }
            catch (OperationCanceledException) { /* cancelación normal */ }
            catch (Exception ex)
            {
                ErrorOccurred?.Invoke($"Error en captura: {ex.Message}");
            }
            finally
            {
                _elapsed.Stop();
                // Cada llamada en su propio try para que un fallo no bloquee las siguientes
                try { _capture.Stop(); }
                catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[WGC Stop] {ex.Message}"); }
                try { _encoder.Stop(); }
                catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[FFmpeg Stop] {ex.Message}"); }
                State = RecordingState.Idle;
                RecordingStopped?.Invoke(OutputFilePath ?? "");
            }
        }, token);
    }

    public void Pause()
    {
        if (State == RecordingState.Recording)
        {
            State = RecordingState.Paused;
            _elapsed.Stop();
        }
    }

    public void Resume()
    {
        if (State == RecordingState.Paused)
        {
            State = RecordingState.Recording;
            _elapsed.Start();
        }
    }

    public void Stop() => StopInternal(fromTimer: false);

    private void StopInternal(bool fromTimer)
    {
        if (State is RecordingState.Idle or RecordingState.Stopping) return;
        State = RecordingState.Stopping;
        _cts?.Cancel();
    }

    public void Dispose()
    {
        Stop();
        _captureTask?.Wait(5_000);
        _capture.Dispose();
        _encoder.Dispose();
        _cts?.Dispose();
    }
}

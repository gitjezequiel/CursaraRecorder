using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;

namespace CursaraRecorder.Services;

/// <summary>
/// Envía frames BGRA crudos a FFmpeg via stdin pipe y genera MP4/H.264.
/// FFmpeg debe estar en el directorio de la app o en el PATH del sistema.
/// </summary>
public sealed class FfmpegEncoderService : IDisposable
{
    private Process? _ffmpegProcess;
    private Stream? _ffmpegStdin;
    private bool _disposed;

    public bool IsRunning => _ffmpegProcess is { HasExited: false };

    /// <summary>
    /// Inicia FFmpeg listo para recibir frames BGRA por stdin.
    /// </summary>
    /// <param name="outputPath">Ruta completa del archivo MP4 a generar.</param>
    /// <param name="width">Ancho en píxeles (debe ser par).</param>
    /// <param name="height">Alto en píxeles (debe ser par).</param>
    /// <param name="fps">Frames por segundo (30 o 60).</param>
    /// <param name="crf">Calidad H.264: 0–51 (18=alta, 23=media, 28=baja).</param>
    public void Start(string outputPath, int width, int height, int fps, int crf = 23)
    {
        if (IsRunning)
            throw new InvalidOperationException("FFmpeg ya está ejecutándose.");

        string ffmpegExe = FindFfmpeg();

        // bgra coincide con Format32bppArgb de GDI+ (orden de bytes: B G R A)
        string args = string.Join(" ",
            $"-y",
            $"-f rawvideo",
            $"-pixel_format bgra",
            $"-video_size {width}x{height}",
            $"-framerate {fps}",
            $"-i pipe:0",
            $"-c:v libx264",
            $"-preset veryfast",
            $"-crf {crf}",
            $"-pix_fmt yuv420p",
            $"-movflags +faststart",
            $"-an",
            $"\"{outputPath}\""
        );

        var psi = new ProcessStartInfo
        {
            FileName = ffmpegExe,
            Arguments = args,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardError = true,
        };

        _ffmpegProcess = Process.Start(psi)
            ?? throw new InvalidOperationException("No se pudo iniciar FFmpeg.");

        _ffmpegStdin = _ffmpegProcess.StandardInput.BaseStream;

        // Guardar stderr completo en log para diagnóstico
        string logPath = Path.Combine(Path.GetTempPath(), "CursaraRecorder_ffmpeg.log");
        _ = Task.Run(async () =>
        {
            try
            {
                using var log = new StreamWriter(logPath, append: false);
                await log.WriteLineAsync($"CMD: {ffmpegExe} {args}");
                await log.WriteLineAsync("--- STDERR ---");
                string? line;
                while ((line = await _ffmpegProcess.StandardError.ReadLineAsync()) != null)
                {
                    Debug.WriteLine($"[FFmpeg] {line}");
                    await log.WriteLineAsync(line);
                }
            }
            catch { /* proceso terminado */ }
        });
    }

    /// <summary>
    /// Escribe un frame BGRA. Llamar desde el hilo de captura.
    /// El array debe tener exactamente width * height * 4 bytes.
    /// </summary>
    public void WriteFrame(byte[] bgraData)
    {
        if (_ffmpegStdin == null || !IsRunning) return;

        try
        {
            _ffmpegStdin.Write(bgraData, 0, bgraData.Length);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[FFmpeg] Error escribiendo frame: {ex.Message}");
        }
    }

    /// <summary>
    /// Cierra el stdin de FFmpeg para que finalice el archivo MP4 correctamente
    /// y espera a que FFmpeg termine. Timeout de 10 segundos.
    /// </summary>
    public void Stop()
    {
        if (_ffmpegProcess == null) return;

        // Cerrar stdin envía EOF a FFmpeg → empieza a finalizar el archivo MP4
        try { _ffmpegStdin?.Close(); } catch { }
        _ffmpegStdin = null;

        try
        {
            // Esperar hasta 15 segundos para que FFmpeg escriba el moov atom
            if (!_ffmpegProcess.WaitForExit(15_000))
            {
                Debug.WriteLine("[FFmpeg] Timeout → Kill forzoso.");
                try { _ffmpegProcess.Kill(entireProcessTree: true); } catch { }
                _ffmpegProcess.WaitForExit(2_000);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[FFmpeg] Error esperando salida: {ex.Message}");
        }
        finally
        {
            _ffmpegProcess?.Dispose();
            _ffmpegProcess = null;
        }
    }

    private static string FindFfmpeg()
    {
        // Primero buscar junto al ejecutable
        string appDir = AppDomain.CurrentDomain.BaseDirectory;
        string local = Path.Combine(appDir, "ffmpeg.exe");
        if (File.Exists(local)) return local;

        // Buscar en PATH
        foreach (string dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
        {
            string candidate = Path.Combine(dir.Trim(), "ffmpeg.exe");
            if (File.Exists(candidate)) return candidate;
        }

        throw new FileNotFoundException(
            "ffmpeg.exe no encontrado. Colócalo en el mismo directorio que la app o agrégalo al PATH del sistema.");
    }

    public static bool IsFfmpegAvailable()
    {
        try { FindFfmpeg(); return true; }
        catch { return false; }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }
}

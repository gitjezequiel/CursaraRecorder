using System;
using System.IO;

namespace CursaraRecorder.Models;

public class RecordingSettings
{
    public int Fps { get; set; } = 30;

    public string OutputFolder { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "Cursara");

    public string FileNamePrefix { get; set; } = "Cursara";

    // null = sin límite
    public TimeSpan? MaxDuration { get; set; }

    // CRF 0-51: menor = mejor calidad. 18-28 es rango útil.
    public int Crf { get; set; } = 23;

    public string BuildOutputPath()
    {
        Directory.CreateDirectory(OutputFolder);
        string ts = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss");
        return Path.Combine(OutputFolder, $"{FileNamePrefix}_{ts}.mp4");
    }
}

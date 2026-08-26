using System;

namespace CursaraRecorder.Models;

public class WindowInfo
{
    public IntPtr Handle { get; set; }
    public string Title { get; set; } = "";
    public string ProcessName { get; set; } = "";

    public override string ToString() =>
        string.IsNullOrWhiteSpace(ProcessName) ? Title : $"{Title}  [{ProcessName}]";
}

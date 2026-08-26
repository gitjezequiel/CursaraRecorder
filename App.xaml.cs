using System;
using System.IO;
using System.Windows;
using Application = System.Windows.Application;
using MessageBox = System.Windows.MessageBox;

namespace CursaraRecorder;

public partial class App : Application
{
    private static readonly string LogFile =
        Path.Combine(Path.GetTempPath(), "CursaraRecorder_crash.txt");

    protected override void OnStartup(StartupEventArgs e)
    {
        // Capturar cualquier excepción no controlada antes de que llegue a la UI
        AppDomain.CurrentDomain.UnhandledException += (_, ex) =>
        {
            string msg = ex.ExceptionObject?.ToString() ?? "Error desconocido";
            File.WriteAllText(LogFile, $"[UnhandledException]\n{msg}");
        };

        DispatcherUnhandledException += (_, ex) =>
        {
            string msg = ex.Exception?.ToString() ?? "Error desconocido";
            File.WriteAllText(LogFile, $"[DispatcherUnhandledException]\n{msg}");
            MessageBox.Show(
                $"Error inesperado:\n{ex.Exception?.Message}",
                "Cursara Recorder - Error",
                MessageBoxButton.OK, MessageBoxImage.Error);
            ex.Handled = true;
        };

        File.WriteAllText(LogFile, "OnStartup: OK\n");

        try
        {
            base.OnStartup(e);
            File.AppendAllText(LogFile, "base.OnStartup: OK\n");
        }
        catch (Exception ex)
        {
            File.AppendAllText(LogFile, $"base.OnStartup CRASH:\n{ex}\n");
            throw;
        }
    }
}

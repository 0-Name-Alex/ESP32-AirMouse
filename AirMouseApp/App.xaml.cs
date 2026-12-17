using System;
using System.IO;
using System.Windows;

namespace AirMouseApp;

public partial class App : Application
{
    private static readonly string LogDir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AirMouseStudio");

    protected override void OnStartup(StartupEventArgs e)
    {
        AppDomain.CurrentDomain.UnhandledException += (_, args) => WriteLog("AppDomain", args.ExceptionObject as Exception);
        DispatcherUnhandledException += (_, args) => WriteLog("Dispatcher", args.Exception);
        base.OnStartup(e);
    }

    private static void WriteLog(string source, Exception? ex)
    {
        try
        {
            Directory.CreateDirectory(LogDir);
            File.AppendAllText(Path.Combine(LogDir, "error.log"),
                $"[{DateTime.Now:O}] {source}: {ex}\n");
        }
        catch { }
    }
}

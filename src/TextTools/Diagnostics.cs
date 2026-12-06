using System.IO;

namespace IllustratorTextTools;

internal static class Diagnostics
{
    private static readonly object Gate = new();
    public static void Write(string message)
    {
        try
        {
            lock (Gate)
            {
                var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "IllustratorTextTools", "logs");
                Directory.CreateDirectory(folder);
                var path = Path.Combine(folder, "listener.log");
                if (File.Exists(path) && new FileInfo(path).Length > 4 * 1024 * 1024) File.Move(path, path + ".previous", true);
                File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} pid={Environment.ProcessId} {message}{Environment.NewLine}");
            }
        }
        catch { }
    }

    public static void StopGuard()
    {
        try
        {
            using var stop = EventWaitHandle.OpenExisting(@"Local\IllustratorTextToolsStopGuard");
            stop.Set();
        }
        catch { }
        Write("user requested exit");
    }
}

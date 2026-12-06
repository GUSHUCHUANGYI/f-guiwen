using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace IllustratorTextTools;

internal static class RecoveryCleanup
{
    public static void Record(string cancelPath)
    {
        using var process = Process.GetCurrentProcess();
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(cancelPath)!, "owner.json"), JsonSerializer.Serialize(new
        { product = "IllustratorTextTools", pid = process.Id, startTicks = process.StartTime.ToUniversalTime().Ticks }));
    }
    public static void Sweep()
    {
        try
        {
            var logical = Path.Combine(Path.GetTempPath(), "IllustratorTextTools");
            if (!Directory.Exists(logical)) return;
            var root = PathIdentity.Resolve(logical);
            foreach (var directory in Directory.EnumerateDirectories(root))
            {
                try
                {
                    if (!Regex.IsMatch(Path.GetFileName(directory), "^[0-9a-f]{32}$") ||
                        (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) continue;
                    var ownerPath = Path.Combine(directory, "owner.json");
                    if (!File.Exists(ownerPath) || new FileInfo(ownerPath).Length > 2048) continue;
                    using var json = JsonDocument.Parse(File.ReadAllText(ownerPath));
                    var owner = json.RootElement;
                    if (owner.GetProperty("product").GetString() != "IllustratorTextTools") continue;
                    try
                    {
                        using var process = Process.GetProcessById(owner.GetProperty("pid").GetInt32());
                        if (process.StartTime.ToUniversalTime().Ticks == owner.GetProperty("startTicks").GetInt64()) continue;
                    }
                    catch (ArgumentException) { } // No process has this PID.
                    // An unexpected access error is caught outside and retained.
                    File.WriteAllText(Path.Combine(directory, "cancelled.flag"), "owner exited; reject late writes");
                    foreach (var file in Directory.EnumerateFiles(directory, "visible-image-*.png"))
                        if (Regex.IsMatch(Path.GetFileName(file), "^visible-image-[0-6]\\.png$") &&
                            (File.GetAttributes(file) & FileAttributes.ReparsePoint) == 0) try { File.Delete(file); } catch { }
                    // Retain the small marker: a native call may resume after
                    // a long Illustrator modal dialog or suspension.
                }
                catch { }
            }
        }
        catch { }
    }
}

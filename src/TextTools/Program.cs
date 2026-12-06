using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;

namespace IllustratorTextTools;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        SetErrorMode(0x0001 | 0x0002 | 0x8000);
        try { SetProcessDpiAwarenessContext((IntPtr)(-4)); } catch (EntryPointNotFoundException) { }
        string? Value(string option) { var i = Array.IndexOf(args, option); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
        var report = Value("--report");
        if (args.Contains("--verify-host"))
        {
            try
            {
                var host = new IllustratorBridge(responseTimeout: TimeSpan.FromSeconds(15)).CallAsync("checkHost", new { }).GetAwaiter().GetResult();
                if (report != null) File.WriteAllText(report, JsonSerializer.Serialize(new { ok = true, version = "0.1.7", host }));
            }
            catch (Exception error)
            {
                Environment.ExitCode = 1;
                if (report != null) File.WriteAllText(report, JsonSerializer.Serialize(new { ok = false, message = error.Message }));
            }
            return;
        }
        if (args.Contains("--verify-runtime"))
        {
            try
            {
                using var engines = new LocalEngines();
                engines.VerifyRuntimeAsync().GetAwaiter().GetResult();
                if (report != null) File.WriteAllText(report, JsonSerializer.Serialize(new { ok = true, version = "0.1.7" }));
            }
            catch (Exception error)
            {
                Environment.ExitCode = 1;
                if (report != null) File.WriteAllText(report, JsonSerializer.Serialize(new { ok = false, message = error.Message }));
            }
            return;
        }
        if (args.Contains("--shutdown"))
        {
            try { using var stop = EventWaitHandle.OpenExisting(@"Local\IllustratorTextToolsExit"); stop.Set(); } catch { }
            return;
        }
        if (Value("--action") is string action)
        {
            try
            {
                using var engines = new LocalEngines();
                var result = new TextActions(engines).RunAsync(action, _ => { }, CancellationToken.None).GetAwaiter().GetResult();
                if (report != null) File.WriteAllText(report, JsonSerializer.Serialize(new { ok = true, message = result }));
            }
            catch (Exception error)
            {
                Environment.ExitCode = 1;
                if (report != null) File.WriteAllText(report, JsonSerializer.Serialize(new { ok = false, message = error.Message }));
            }
            return;
        }
        var preview = Value("--capture-preview");
        using var mutex = new Mutex(false, preview == null ? @"Local\IllustratorTextToolsSingleInstance" : @"Local\IllustratorTextToolsPreview-" + Environment.ProcessId);
        bool owns;
        try { owns = mutex.WaitOne(0); } catch (AbandonedMutexException) { owns = true; }
        if (!owns)
        {
            // Startup and recovery may repeat --listen. Keep that idempotent:
            // an existing hidden panel must not open merely because AI starts.
            if (!args.Contains("--listen"))
                try { using var signal = EventWaitHandle.OpenExisting(@"Local\IllustratorTextToolsShow"); signal.Set(); } catch { }
            return;
        }
        var suffix = preview == null ? "" : "-preview-" + Environment.ProcessId;
        using var show = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\IllustratorTextToolsShow" + suffix);
        using var exit = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\IllustratorTextToolsExit" + suffix);
        using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, @"Local\IllustratorTextToolsReady" + suffix);
        using var ping = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\IllustratorTextToolsPing" + suffix);
        using var pong = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\IllustratorTextToolsPong" + suffix);
        using var restart = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\IllustratorTextToolsRestart" + suffix);
        try
        {
            if (preview == null) Diagnostics.Write(args.Contains("--listen") ? "listener starting" : "panel starting");
            if (preview == null) RecoveryCleanup.Sweep();
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var window = new PanelWindow(preview != null); app.MainWindow = window;
            ready.Reset();
            var wait = ThreadPool.RegisterWaitForSingleObject(show, (_, _) => window.Dispatcher.BeginInvoke(window.OpenPanel), null, Timeout.Infinite, false);
            var stopWait = ThreadPool.RegisterWaitForSingleObject(exit, (_, _) => EmergencyShutdown.Exit(), null, Timeout.Infinite, false);
            var healthWait = ThreadPool.RegisterWaitForSingleObject(ping, (_, _) => window.Dispatcher.BeginInvoke(() => { if (window.IsHealthy) pong.Set(); }), null, Timeout.Infinite, false);
            var restartWait = ThreadPool.RegisterWaitForSingleObject(restart, (_, _) => EmergencyShutdown.Exit(false), null, Timeout.Infinite, false);
            app.Exit += (_, _) => { wait.Unregister(null); stopWait.Unregister(null); healthWait.Unregister(null); restartWait.Unregister(null); };
            app.DispatcherUnhandledException += (_, e) => { Diagnostics.Write("UI failure: " + e.Exception); e.Handled = true; EmergencyShutdown.Exit(false); };
            app.Dispatcher.BeginInvoke(() =>
            {
                // Create the native window and hooks without exposing a frame.
                new System.Windows.Interop.WindowInteropHelper(window).EnsureHandle();
                if (preview != null)
                {
                    if (args.Contains("--preview-tools")) window.SetPage(true);
                    window.Show();
                    window.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => { if (args.Contains("--preview-busy")) window.SetPreviewBusy(); if (args.Contains("--preview-result")) window.SetPreviewResult(); window.CapturePreview(preview); app.Shutdown(); });
                }
                else if (!args.Contains("--listen")) window.OpenPanel();
                if (preview == null)
                {
                    var stateFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "IllustratorTextTools");
                    Directory.CreateDirectory(stateFolder);
                    File.WriteAllText(Path.Combine(stateFolder, "listener-state.json"), JsonSerializer.Serialize(new { pid = Environment.ProcessId, root = AppContext.BaseDirectory, version = "0.1.7" }));
                    Diagnostics.Write("listener ready"); ready.Set();
                }
            });
            app.Run();
            if (preview == null) Diagnostics.Write("listener stopped");
        }
        catch (Exception error)
        {
            Diagnostics.Write("startup failed: " + error.GetType().Name + " " + error.Message);
            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "IllustratorTextTools");
            try { Directory.CreateDirectory(folder); File.WriteAllText(Path.Combine(folder, "startup-error.txt"), error.ToString()); } catch { }
            Environment.ExitCode = 1;
            if (!args.Contains("--listen")) MessageBox.Show("文字助手启动失败：" + error.Message, "AI文字助手");
        }
        finally { if (owns) mutex.ReleaseMutex(); }
    }
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern uint SetErrorMode(uint mode);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr context);
}

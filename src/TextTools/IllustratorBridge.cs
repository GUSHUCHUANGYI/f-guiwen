using Microsoft.Win32;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;

namespace IllustratorTextTools;

internal sealed class IllustratorBridge(Func<string, string>? invoke = null, TimeSpan? responseTimeout = null, string? queueName = null)
{
    private readonly string _host = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "assets", "host.jsx"));
    private readonly SemaphoreSlim _gate = new(1);
    private readonly ConcurrentDictionary<Task<string>, byte> _native = new();
    public bool HasPendingCalls => _native.Keys.Any(task => !task.IsCompleted);
    public void ReleaseWhenIdle(IDisposable lease)
    {
        var pending = _native.Keys.ToArray();
        if (pending.Length == 0) lease.Dispose();
        else _ = Task.WhenAll(pending).ContinueWith(_ => lease.Dispose(), TaskScheduler.Default);
    }
    private static void MarkCancelled(object payload)
    {
        try
        {
            var data = JsonSerializer.SerializeToElement(payload);
            if (data.TryGetProperty("cancelPath", out var path) && path.GetString() is string file) File.WriteAllText(file, "cancelled");
        }
        catch { }
    }
    public void CleanupWhenIdle(string directory)
    {
        var pending = _native.Keys.ToArray();
        void Cleanup() { try { Directory.Delete(directory, recursive: true); } catch { } }
        if (pending.Length == 0) Cleanup();
        else _ = Task.WhenAll(pending).ContinueWith(_ => Cleanup(), TaskScheduler.Default);
    }

    public async Task<JsonElement> CallAsync(string action, object payload, CancellationToken cancellation = default)
    {
        await _gate.WaitAsync(cancellation);
        var timer = Stopwatch.StartNew();
        Diagnostics.Write("Illustrator call started: " + action);
        try
        {
            if (HasPendingCalls) throw new InvalidOperationException("上次 Illustrator 调用仍未结束，请关闭其对话框或等待恢复后重试。");
            var editing = action is "mergeText" or "captureOutlines" or "commitOutlines" or "discardEdit"
                or "prepareOutlineRecord" or "outlineWithRecord" or "captureRecorded" or "commitRecorded" or "nativeOutline"
                or "embedLegacyHistory";
            var host = editing ? File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "assets", "host-edit.jsx")) : _host;
            var payloadJson = JsonSerializer.SerializeToElement(payload);
            var script = host + (editing ? "\nTextToolsEditDispatch(" : "\nTextToolsDispatch(")
                + JsonSerializer.Serialize(action) + "," + payloadJson.GetRawText() + ");";
            var completed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            _native.TryAdd(completed.Task, 0);
            _ = completed.Task.ContinueWith(task => { _native.TryRemove(task, out _); if (task.IsFaulted) _ = task.Exception; }, TaskScheduler.Default);
            var thread = new Thread(() =>
            {
                object? ai = null;
                using var queue = new Mutex(false, queueName ?? @"Local\IllustratorPluginDoJavaScriptQueue");
                var owns = false;
                try
                {
                    try { owns = queue.WaitOne(TimeSpan.FromSeconds(10)); }
                    catch (AbandonedMutexException) { owns = true; }
                    if (!owns) throw new InvalidOperationException("Illustrator 正在处理其他插件，请稍后重试。");
                    cancellation.ThrowIfCancellationRequested();
                    if (invoke == null) ai = GetRunningIllustrator();
                    var result = InvokeWithBusyRetry(() => invoke != null
                        ? invoke(script)
                        : ai!.GetType().InvokeMember("DoJavaScript", BindingFlags.InvokeMethod, null, ai, [script]),
                        action, cancellation);
                    completed.TrySetResult(Convert.ToString(result) ?? "");
                }
                catch (Exception error) { completed.TrySetException(error is TargetInvocationException { InnerException: not null } wrapper ? wrapper.InnerException! : error); }
                finally
                {
                    if (ai != null && Marshal.IsComObject(ai))
                        try { Marshal.FinalReleaseComObject(ai); } catch { }
                    if (owns) queue.ReleaseMutex();
                }
            }) { IsBackground = true, Name = "Illustrator Text Tools COM STA" };
            thread.SetApartmentState(ApartmentState.STA);
            try { thread.Start(); } catch (Exception error) { completed.TrySetException(error); }
            // Do not release the shared queue while a native call is in flight.
            // Illustrator can finish its current modal interaction first.
            string raw;
            try { raw = await completed.Task.WaitAsync(responseTimeout ?? TimeSpan.FromSeconds(45), cancellation); }
            catch (TimeoutException)
            { MarkCancelled(payload); Diagnostics.Write("Illustrator call timed out: " + action); throw new TimeoutException("Illustrator 响应超时，任务已作废；关闭 Illustrator 的对话框或等待其恢复后可重试。"); }
            catch (OperationCanceledException) { MarkCancelled(payload); throw; }
            using var json = JsonDocument.Parse(raw);
            var data = json.RootElement.Clone();
            if (!data.GetProperty("ok").GetBoolean())
            {
                if (data.TryGetProperty("line", out var line)) Diagnostics.Write("Illustrator script failed: action=" + action + ", line=" + line);
                throw new InvalidOperationException(data.GetProperty("message").GetString());
            }
            return data;
        }
        finally { Diagnostics.Write("Illustrator call ended: " + action + ", ms=" + timer.ElapsedMilliseconds); _gate.Release(); }
    }

    private static object GetRunningIllustrator()
    {
        var running = System.Diagnostics.Process.GetProcessesByName("Illustrator");
        try
        {
            if (running.Length != 1) throw new InvalidOperationException(running.Length == 0
                ? "没有找到正在运行的 Illustrator，请先打开 Illustrator。"
                : "检测到多个 Illustrator 进程，请保留一个后重试，避免写入错误的文档。");
            // Process.MainWindowHandle / Responding are UI heuristics, not COM readiness.
            // A transient zero handle or slow paint must not discard completed OCR work.
            var window = FindIllustratorWindow(running[0].Id);
            EnsureWindowAvailable(window, window == IntPtr.Zero || IsWindowEnabled(window));
            Diagnostics.Write("Illustrator connection: pid=" + running[0].Id + ", window=" + window);
        }
        finally { foreach (var process in running) process.Dispose(); }
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "Illustrator.Application", "Illustrator.Application.30", "Illustrator.Application.29", "Illustrator.Application.28" };
        try
        {
            using var root = RegistryKey.OpenBaseKey(RegistryHive.ClassesRoot, RegistryView.Registry64);
            foreach (var key in root.GetSubKeyNames())
                if (key.StartsWith("Illustrator.Application.", StringComparison.OrdinalIgnoreCase)) ids.Add(key);
        }
        catch (System.Security.SecurityException) { }
        foreach (var id in ids)
        {
            try
            {
                if (CLSIDFromProgID(id, out var clsid) == 0 && GetActiveObject(ref clsid, IntPtr.Zero, out var instance) == 0 && instance != null)
                    return instance;
            }
            catch { }
        }
        throw new InvalidOperationException("没有找到正在运行的 Illustrator，请先打开 Illustrator。");
    }

    internal static void EnsureWindowAvailable(IntPtr window, bool enabled)
    {
        if (window != IntPtr.Zero && !enabled)
            throw new InvalidOperationException("请先关闭 Illustrator 的对话框，再重试当前功能。");
    }

    private static IntPtr FindIllustratorWindow(int processId)
    {
        var result = IntPtr.Zero;
        EnumWindows((window, _) =>
        {
            GetWindowThreadProcessId(window, out var owner);
            if (owner != (uint)processId || !IsWindowVisible(window)) return true;
            var name = new StringBuilder(128);
            GetClassName(window, name, name.Capacity);
            if (!name.ToString().Equals("illustrator", StringComparison.OrdinalIgnoreCase)) return true;
            result = window;
            return false;
        }, IntPtr.Zero);
        return result;
    }

    internal static object? InvokeWithBusyRetry(Func<object?> call, string action, CancellationToken cancellation, TimeSpan? retryTimeout = null)
    {
        var timer = Stopwatch.StartNew();
        var limit = retryTimeout ?? TimeSpan.FromSeconds(8);
        var attempts = 0;
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            try { return call(); }
            catch (Exception error) when (IsRejectedCall(error))
            {
                // These HRESULTs mean COM rejected the call before executing it.
                // Never retry a timeout, disconnect, script error or an uncertain write.
                if (timer.Elapsed >= limit)
                    throw new InvalidOperationException("Illustrator 持续忙碌或正在等待对话框响应，请恢复后重试。", error);
                if (attempts++ == 0) Diagnostics.Write("Illustrator busy; retrying rejected call: " + action);
                var delay = Math.Min(200, Math.Max(1, (int)(limit - timer.Elapsed).TotalMilliseconds));
                if (cancellation.WaitHandle.WaitOne(delay)) cancellation.ThrowIfCancellationRequested();
            }
        }
    }

    private static bool IsRejectedCall(Exception error)
    {
        while (error is TargetInvocationException { InnerException: not null }) error = error.InnerException;
        return error is COMException && (error.HResult == unchecked((int)0x80010001)
            || error.HResult == unchecked((int)0x8001010A));
    }

    [DllImport("ole32.dll", CharSet = CharSet.Unicode)]
    private static extern int CLSIDFromProgID(string progId, out Guid clsid);
    [DllImport("oleaut32.dll")]
    private static extern int GetActiveObject(ref Guid clsid, IntPtr reserved, [MarshalAs(UnmanagedType.Interface)] out object? instance);
    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(IntPtr window);
    private delegate bool EnumWindowCallback(IntPtr window, IntPtr state);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowCallback callback, IntPtr state);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr window, StringBuilder name, int capacity);
}

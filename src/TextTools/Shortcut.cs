using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Threading;

namespace IllustratorTextTools;

internal sealed class Shortcut : IDisposable
{
    private readonly Func<bool> _visible, _busy, _locked;
    private readonly Action _show, _hide, _abort;
    private readonly Action<int>? _zoom;
    private readonly Action? _recordOutline;
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly Thread _thread;
    private readonly System.Threading.Timer _processTimer;
    private readonly HookProc _keyboardCallback, _mouseCallback;
    private readonly ManualResetEventSlim _ready = new();
    private IntPtr _keyboard, _mouse, _origin;
    private uint _threadId;
    private bool _held, _opened, _swallow;
    private bool _outlineHeld;
    private long _started, _lastDown, _refreshed, _heartbeat;
    private Dictionary<uint, IntPtr> _illustratorWindows = [];
    private int _processRefreshing;
    private static readonly int[] Modifiers = [0x10, 0x11, 0x12, 0x5B, 0x5C];
    private HookData _original;
    private Exception? _startupError;
    private static readonly UIntPtr ReplayTag = new(0x47435431);
    public bool IsHealthy => _thread.IsAlive && Stopwatch.GetElapsedTime(Volatile.Read(ref _heartbeat)).TotalSeconds < 5;

    public Shortcut(Func<bool> visible, Func<bool> busy, Func<bool> locked, Action show, Action hide, Action abort,
        Action<int>? zoom = null, Action? recordOutline = null)
    {
        _visible = visible; _busy = busy; _locked = locked;
        _show = show; _hide = hide; _abort = abort;
        _zoom = zoom;
        _recordOutline = recordOutline;
        _keyboardCallback = SafeKeyboard; _mouseCallback = SafeMouse;
        _processTimer = new System.Threading.Timer(_ => RefreshProcesses(), null, TimeSpan.Zero, TimeSpan.FromSeconds(1));
        _thread = new Thread(Run) { IsBackground = true, Name = "Text Tools input listener" };
        _thread.Start();
        if (!_ready.Wait(TimeSpan.FromSeconds(5))) { Dispose(); throw new TimeoutException("快捷键监听启动超时。"); }
        if (_startupError != null) { Dispose(); throw new InvalidOperationException("快捷键监听启动失败。", _startupError); }
    }

    private void Run()
    {
        _threadId = GetCurrentThreadId();
        try
        {
            // Own message loop: callbacks never wait on the WPF UI.
            PeekMessage(out _, IntPtr.Zero, 0, 0, 0);
            RefreshHooks();
            if (SetTimer(IntPtr.Zero, (UIntPtr)1, 25, IntPtr.Zero) == UIntPtr.Zero)
                throw new Win32Exception(Marshal.GetLastWin32Error());
            Volatile.Write(ref _heartbeat, Stopwatch.GetTimestamp());
            _ready.Set();
            while (GetMessage(out var message, IntPtr.Zero, 0, 0) > 0)
            {
                if (message.Id == 0x113) Tick();
                else { TranslateMessage(ref message); DispatchMessage(ref message); }
            }
        }
        catch (Exception error) { _startupError = error; Diagnostics.Write("input listener error: " + error.Message); _ready.Set(); }
        finally
        {
            if (_keyboard != IntPtr.Zero) UnhookWindowsHookEx(_keyboard);
            if (_mouse != IntPtr.Zero) UnhookWindowsHookEx(_mouse);
            KillTimer(IntPtr.Zero, (UIntPtr)1);
        }
    }

    private void RefreshHooks()
    {
        var keyboard = SetWindowsHookEx(13, _keyboardCallback, GetModuleHandle(null), 0);
        var mouse = SetWindowsHookEx(14, _mouseCallback, GetModuleHandle(null), 0);
        if (keyboard == IntPtr.Zero || mouse == IntPtr.Zero)
        {
            var error = Marshal.GetLastWin32Error();
            if (keyboard != IntPtr.Zero) UnhookWindowsHookEx(keyboard);
            if (mouse != IntPtr.Zero) UnhookWindowsHookEx(mouse);
            throw new Win32Exception(error);
        }
        if (_keyboard != IntPtr.Zero) UnhookWindowsHookEx(_keyboard);
        if (_mouse != IntPtr.Zero) UnhookWindowsHookEx(_mouse);
        _keyboard = keyboard; _mouse = mouse;
        _refreshed = Stopwatch.GetTimestamp();
        // Never write files synchronously on the hook's message-loop thread.
        ThreadPool.QueueUserWorkItem(_ => Diagnostics.Write("keypad 1 hooks installed/refreshed"));
    }

    private void RefreshProcesses()
    {
        if (Interlocked.Exchange(ref _processRefreshing, 1) != 0) return;
        try
        {
            // Process/window enumeration can stall under load. Publish a new
            // snapshot from the pool without blocking input or the WPF thread.
            var windows = new Dictionary<uint, IntPtr>();
            foreach (var process in Process.GetProcessesByName("Illustrator"))
                using (process)
                    try { windows[(uint)process.Id] = process.MainWindowHandle; }
                    catch (InvalidOperationException) { }
            Volatile.Write(ref _illustratorWindows, windows);
        }
        catch (Exception error) { Diagnostics.Write("Illustrator process refresh deferred: " + error.Message); }
        finally { Volatile.Write(ref _processRefreshing, 0); }
    }

    private bool AiWindow(IntPtr window, bool includePanel = true)
    {
        GetWindowThreadProcessId(window, out var pid);
        if (includePanel && pid == Environment.ProcessId) return true;
        return Volatile.Read(ref _illustratorWindows).ContainsKey(pid);
    }
    public bool IsIllustratorForeground() => AiWindow(GetForegroundWindow());
    public bool HasIllustrator => Volatile.Read(ref _illustratorWindows).Count != 0;
    private bool DocumentWindow(IntPtr window)
    {
        GetWindowThreadProcessId(window, out var pid);
        // A modal dialog must remain usable while a translation holds the
        // document selection; otherwise the COM wait and input lock can trap
        // each other until the timeout.
        return Volatile.Read(ref _illustratorWindows).TryGetValue(pid, out var main) && main != IntPtr.Zero && GetAncestor(window, 2) == main;
    }
    private bool Eligible()
    {
        var foreground = GetForegroundWindow();
        if (!AiWindow(foreground)) return false;
        // Cancellation remains available even while a modifier is held.
        if (_busy()) return true;
        foreach (var vk in Modifiers)
            if ((GetAsyncKeyState(vk) & 0x8000) != 0) return false;
        var gui = new GuiThreadInfo { Size = (uint)Marshal.SizeOf<GuiThreadInfo>() };
        var thread = GetWindowThreadProcessId(foreground, out _);
        if (GetGUIThreadInfo(thread, ref gui) && gui.Focus != IntPtr.Zero)
        {
            var name = new StringBuilder(128); GetClassName(gui.Focus, name, name.Capacity);
            if (name.ToString().Contains("edit", StringComparison.OrdinalIgnoreCase)) return false;
        }
        return true;
    }
    private void Post(Action action) { if (!_dispatcher.HasShutdownStarted) _dispatcher.BeginInvoke(action); }
    private IntPtr SafeKeyboard(int code, IntPtr wp, IntPtr lp)
    {
        try { return HandleKeyboard(code, wp, lp); }
        catch { ResetGesture(); return CallNextHookEx(_keyboard, code, wp, lp); }
    }
    private IntPtr SafeMouse(int code, IntPtr wp, IntPtr lp)
    {
        try { return HandleMouse(code, wp, lp); }
        catch { return CallNextHookEx(_mouse, code, wp, lp); }
    }
    private IntPtr HandleKeyboard(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code < 0) return CallNextHookEx(_keyboard, code, wParam, lParam);
        var data = Marshal.PtrToStructure<HookData>(lParam);
        if (data.Extra == ReplayTag) return CallNextHookEx(_keyboard, code, wParam, lParam);
        var down = wParam == (IntPtr)0x100 || wParam == (IntPtr)0x104;
        var up = wParam == (IntPtr)0x101 || wParam == (IntPtr)0x105;
        if (data.VirtualKey == 0x4F)
        {
            if (up && _outlineHeld) { _outlineHeld = false; return (IntPtr)1; }
            if (down && _outlineHeld) return (IntPtr)1;
            if (_recordOutline != null && down && !_busy() && CanRecordOutline(
                (GetAsyncKeyState(0x11) & 0x8000) != 0, (GetAsyncKeyState(0x10) & 0x8000) != 0,
                (GetAsyncKeyState(0x12) & 0x8000) != 0,
                (GetAsyncKeyState(0x5B) & 0x8000) != 0 || (GetAsyncKeyState(0x5C) & 0x8000) != 0,
                DocumentWindow(GetForegroundWindow())))
            {
                _outlineHeld = true;
                Post(_recordOutline);
                return (IntPtr)1;
            }
        }
        var one = IsKeypadOne(data.VirtualKey, data.Scan, data.Flags);
        if (!one)
        {
            if (down && _held && !_opened)
            {
                if (!_swallow) ReplayIfSameWindow();
                // This physical press is still down. Repeats must not start
                // another gesture after a different key interrupted it.
                _swallow = true;
            }
            // Keep the translation selection intact. OS switching and other apps remain usable.
            var modifier = data.VirtualKey is 0x10 or 0x11 or 0x12 or 0x5B or 0x5C or >= 0xA0 and <= 0xA5;
            var system = (GetAsyncKeyState(0x5B) & 0x8000) != 0 || (GetAsyncKeyState(0x5C) & 0x8000) != 0 ||
                         (data.VirtualKey is 0x09 or 0x73) && (GetAsyncKeyState(0x12) & 0x8000) != 0;
            if (_locked() && DocumentWindow(GetForegroundWindow()) && !modifier && !system && (down || up)) return (IntPtr)1;
            return CallNextHookEx(_keyboard, code, wParam, lParam);
        }
        if (up && _held) { if (!_opened && !_swallow) ReplayIfSameWindow(); ResetGesture(); return (IntPtr)1; }
        if (down && _held) { _lastDown = Stopwatch.GetTimestamp(); return (IntPtr)1; }
        if (down && Eligible())
        {
            _held = true; _opened = false; _origin = GetForegroundWindow(); _original = data;
            _started = _lastDown = Stopwatch.GetTimestamp();
            if (_busy()) { _opened = _swallow = true; TraceGesture("cancel requested"); ThreadPool.QueueUserWorkItem(_ => _abort()); }
            else if (_visible()) { _swallow = true; TraceGesture("hide requested"); Post(_hide); }
            else { _swallow = false; TraceGesture("hold started"); }
            return (IntPtr)1;
        }
        if (_locked() && DocumentWindow(GetForegroundWindow())) return (IntPtr)1;
        return CallNextHookEx(_keyboard, code, wParam, lParam);
    }
    internal static bool IsKeypadOne(uint virtualKey, uint scan, uint flags) => virtualKey == 0x61 || scan == 0x4F && (flags & 1) == 0;
    internal static bool CanRecordOutline(bool control, bool shift, bool alt, bool windows, bool document) =>
        control && shift && !alt && !windows && document;
    private IntPtr HandleMouse(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0 && wParam.ToInt64() == 0x20A && _visible() && _zoom != null)
        {
            var data = Marshal.PtrToStructure<MouseData>(lParam);
            GetWindowThreadProcessId(WindowFromPoint(data.Point), out var targetPid);
            if (targetPid == Environment.ProcessId)
            {
                var delta = (short)(data.Data >> 16);
                if (delta != 0) Post(() => _zoom(delta));
                return (IntPtr)1;
            }
        }
        if (code >= 0 && _locked() && (wParam.ToInt64() is 0x201 or 0x202 or 0x204 or 0x205 or 0x20B or 0x20C))
        {
            var point = Marshal.PtrToStructure<MouseData>(lParam).Point;
            var target = WindowFromPoint(point);
            if (DocumentWindow(target)) return (IntPtr)1;
        }
        return CallNextHookEx(_mouse, code, wParam, lParam);
    }
    private void Tick()
    {
        Volatile.Write(ref _heartbeat, Stopwatch.GetTimestamp());
        if (_held)
        {
            // Suppressed key events do not reliably update async key state.
            // Use key-up events; a no-repeat watchdog recovers a missing key-up.
            // Showing a layered panel can change the foreground handle. Keep
            // the press consumed until key-up so its repeats cannot hide it.
            if (Stopwatch.GetElapsedTime(_lastDown).TotalSeconds > 3) ResetGesture();
            else if (!_opened && !_swallow)
            {
                if (GetForegroundWindow() != _origin || !Eligible()) { _swallow = true; TraceGesture("hold cancelled by focus change"); }
                else if (Stopwatch.GetElapsedTime(_started).TotalMilliseconds >= 700) { _opened = true; TraceGesture("show requested"); Post(_show); }
            }
        }
        // Refresh removed hooks on their own thread, outside held gestures.
        if (!_held && Stopwatch.GetElapsedTime(_refreshed).TotalSeconds >= 5) RefreshHooks();
    }
    private void ResetGesture() { _held = _opened = _swallow = false; }
    private static void TraceGesture(string message) => ThreadPool.QueueUserWorkItem(_ => Diagnostics.Write("keypad 1 " + message));
    private void ReplayIfSameWindow()
    {
        if (GetForegroundWindow() != _origin) return;
        var flags = 0x0008u | ((_original.Flags & 1) != 0 ? 1u : 0u);
        var inputs = new[] {
            new Input { Type = 1, Union = new InputUnion { Key = new KeyboardInput { Scan = (ushort)_original.Scan, Flags = flags, Extra = ReplayTag } } },
            new Input { Type = 1, Union = new InputUnion { Key = new KeyboardInput { Scan = (ushort)_original.Scan, Flags = flags | 2u, Extra = ReplayTag } } }
        };
        SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>());
    }
    public void Dispose()
    {
        _processTimer.Dispose();
        if (_threadId != 0) PostThreadMessage(_threadId, 0x12, UIntPtr.Zero, IntPtr.Zero);
        if (Thread.CurrentThread != _thread) _thread.Join(300);
    }
    private delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);
    [StructLayout(LayoutKind.Sequential)] private struct HookData { public uint VirtualKey, Scan, Flags, Time; public UIntPtr Extra; }
    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct MouseData { public Point Point; public uint Data, Flags, Time; public UIntPtr Extra; }
    [StructLayout(LayoutKind.Sequential)] private struct Message { public IntPtr Window; public uint Id; public UIntPtr WParam; public IntPtr LParam; public uint Time; public Point Point; public uint Private; }
    [StructLayout(LayoutKind.Sequential)] private struct KeyboardInput { public ushort VirtualKey, Scan; public uint Flags, Time; public UIntPtr Extra; }
    [StructLayout(LayoutKind.Explicit, Size = 32)] private struct InputUnion { [FieldOffset(0)] public KeyboardInput Key; }
    [StructLayout(LayoutKind.Sequential)] private struct Input { public uint Type; public InputUnion Union; }
    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct GuiThreadInfo { public uint Size, Flags; public IntPtr Active, Focus, Capture, Menu, MoveSize, Caret; public Rect CaretRect; }
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetWindowsHookEx(int id, HookProc proc, IntPtr module, uint thread);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? name);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point point);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vk);
    [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hwnd, StringBuilder text, int count);
    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint count, Input[] inputs, int size);
    [DllImport("user32.dll")] private static extern int GetMessage(out Message message, IntPtr window, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool PeekMessage(out Message message, IntPtr window, uint min, uint max, uint flags);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref Message message);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessage(ref Message message);
    [DllImport("user32.dll")] private static extern bool PostThreadMessage(uint thread, uint message, UIntPtr wp, IntPtr lp);
    [DllImport("user32.dll", SetLastError = true)] private static extern UIntPtr SetTimer(IntPtr window, UIntPtr id, uint interval, IntPtr callback);
    [DllImport("user32.dll")] private static extern bool KillTimer(IntPtr window, UIntPtr id);
}

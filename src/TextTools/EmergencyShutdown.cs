namespace IllustratorTextTools;

internal static class EmergencyShutdown
{
    private static int _exiting;
    private static CancellationTokenSource? _operation;
    public static bool IsExiting => Volatile.Read(ref _exiting) != 0;
    public static void SetOperation(CancellationTokenSource? operation) => Interlocked.Exchange(ref _operation, operation);
    public static void Exit(bool stopGuard = true)
    {
        if (Interlocked.Exchange(ref _exiting, 1) != 0) return;
        // The input hook and shutdown event never depend on WPF or COM. Also
        // bound shutdown if a cancellation callback encounters an I/O failure.
        var fallback = new Thread(() => { Thread.Sleep(750); Environment.Exit(0); }) { IsBackground = true };
        fallback.Start();
        if (stopGuard) Diagnostics.StopGuard();
        try { Volatile.Read(ref _operation)?.Cancel(); } catch (ObjectDisposedException) { }
        // Windows closes the engine job and hooks on process termination.
        Environment.Exit(0);
    }
}

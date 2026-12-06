namespace IllustratorTextTools;

// A dedicated thread owns the Windows mutex across async awaits. Windows
// releases abandoned ownership after a crash; package/drive redirection cannot
// split this lock into different files for different launch methods.
internal sealed class OperationLease : IDisposable
{
    private readonly ManualResetEventSlim _ready = new(), _release = new();
    private readonly Thread _thread;
    private bool _owns;
    private Exception? _error;
    private int _disposed;
    private OperationLease()
    {
        _thread = new Thread(() =>
        {
            Mutex? mutex = null;
            try
            {
                mutex = new Mutex(false, @"Local\IllustratorTextToolsOperation");
                try { _owns = mutex.WaitOne(0); } catch (AbandonedMutexException) { _owns = true; }
                _ready.Set();
                if (_owns) _release.Wait();
            }
            catch (Exception error) { _error = error; _ready.Set(); }
            finally { if (_owns) mutex!.ReleaseMutex(); mutex?.Dispose(); _release.Dispose(); }
        }) { IsBackground = true, Name = "Text Tools operation lease" };
        _thread.Start();
        if (!_ready.Wait(TimeSpan.FromSeconds(3))) { Dispose(); throw new TimeoutException("任务互斥启动超时，请稍后重试。"); }
        _ready.Dispose();
        if (!_owns || _error != null) { Dispose(); throw new InvalidOperationException("文字助手仍有任务或 Illustrator 调用未结束；请等待 Illustrator 恢复后重试。", _error); }
    }
    public static OperationLease Acquire() => new();
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _release.Set(); } catch (ObjectDisposedException) { }
        if (Thread.CurrentThread != _thread) _thread.Join(100);
    }
}

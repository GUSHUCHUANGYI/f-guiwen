using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace IllustratorTextTools;

internal sealed class LocalEngines(string? root = null, TimeSpan? ocrTimeout = null) : IDisposable
{
    public async Task VerifyRuntimeAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var python = Launch(Path.Combine(_root, "runtime", "python", "python.exe"), ["-c",
            "import pathlib, rapidocr, onnxruntime, numpy; from PIL import Image; p=pathlib.Path(rapidocr.__file__).parent/'models'; files=list(p.glob('*.onnx')); assert len(files)==3, 'OCR models incomplete'; opts=onnxruntime.SessionOptions(); opts.intra_op_num_threads=1; opts.inter_op_num_threads=1; [onnxruntime.InferenceSession(str(f), opts, providers=['CPUExecutionProvider']) for f in files]; print('ok')"]);
        try
        {
            var output = python.StandardOutput.ReadToEndAsync(timeout.Token);
            await python.WaitForExitAsync(timeout.Token);
            if (python.ExitCode != 0 || (await output).Trim() != "ok") throw new InvalidOperationException("OCR 离线依赖或 CPU 不兼容。请检查完整解压及 Microsoft Visual C++ x64 运行库。");
        }
        finally { Kill(python); }
        var llama = Launch(Path.Combine(_root, "runtime", "llama", "llama-server.exe"), ["--version"]);
        try
        {
            var output = llama.StandardOutput.ReadToEndAsync(timeout.Token);
            await llama.WaitForExitAsync(timeout.Token);
            await output;
            if (llama.ExitCode != 0) throw new InvalidOperationException("本地翻译引擎无法在该电脑启动，请检查 CPU 和 Microsoft Visual C++ x64 运行库。");
        }
        finally { Kill(llama); }
    }
    private Process? _translation;
    private Process? _ocr;
    private HttpClient? _http;
    private string _endpoint = "";
    private readonly string _root = root ?? AppContext.BaseDirectory;
    private ProcessLifetime? _lifetime;
    private readonly SemaphoreSlim _gate = new(1);
    private readonly object _processGate = new();
    private bool _disposed;
    public DateTime LastUsed { get; private set; } = DateTime.UtcNow;

    private Process Launch(string exe, IEnumerable<string> arguments)
    {
        var start = new ProcessStartInfo(exe)
        {
            WorkingDirectory = Path.GetDirectoryName(exe)!,
            UseShellExecute = false, CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false)
        };
        start.Environment["PYTHONDONTWRITEBYTECODE"] = "1";
        start.Environment["PYTHONIOENCODING"] = "utf-8";
        foreach (var arg in arguments) start.ArgumentList.Add(arg);
        Process process;
        lock (_processGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _lifetime ??= new ProcessLifetime();
            process = Process.Start(start) ?? throw new InvalidOperationException("本地引擎启动失败。");
            _lifetime.Attach(process);
            try { process.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
        }
        _ = Task.Run(async () => { try { while (await process.StandardError.ReadLineAsync() != null) { } } catch { } });
        return process;
    }

    private async Task StartTranslationAsync(CancellationToken cancellation)
    {
        if (_translation is { HasExited: false } && _http != null)
        {
            using var healthTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            healthTimeout.CancelAfter(TimeSpan.FromSeconds(3));
            try
            {
                using var healthy = await _http.GetAsync(_endpoint + "/health", healthTimeout.Token);
                if (healthy.IsSuccessStatusCode) return;
            }
            catch (Exception) when (!cancellation.IsCancellationRequested) { }
            cancellation.ThrowIfCancellationRequested();
        }
        StopTranslation();
        var exe = Path.Combine(_root, "runtime", "llama", "llama-server.exe");
        var model = Path.Combine(_root, "models", "Hy-MT2-1.8B-Q4_K_M.gguf");
        if (!File.Exists(exe) || !File.Exists(model))
            throw new InvalidOperationException("本地翻译模型不完整，请重新解压完整插件。");
        using var socket = new TcpListener(IPAddress.Loopback, 0);
        socket.Start(); var port = ((IPEndPoint)socket.LocalEndpoint).Port; socket.Stop();
        var key = Guid.NewGuid().ToString("N");
        _endpoint = "http://127.0.0.1:" + port;
        _translation = Launch(exe, ["--model", model, "--host", "127.0.0.1", "--port", port.ToString(),
            "--api-key", key, "--ctx-size", "8192", "--parallel", "1", "--n-gpu-layers", "0",
            "--threads", Math.Clamp(Environment.ProcessorCount / 2, 1, 8).ToString(), "--jinja", "--no-webui", "--log-disable"]);
        Diagnostics.Write("translation engine starting: pid=" + _translation.Id);
        var translation = _translation;
        _ = Task.Run(async () => { try { while (await translation.StandardOutput.ReadLineAsync() != null) { } } catch { } });
        _http = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromMinutes(4) };
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        using var startupTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        startupTimeout.CancelAfter(TimeSpan.FromSeconds(90));
        var timer = Stopwatch.StartNew();
        while (timer.Elapsed < TimeSpan.FromSeconds(90))
        {
            cancellation.ThrowIfCancellationRequested();
            if (_translation.HasExited) throw new InvalidOperationException("本地翻译引擎未能启动，请检查插件文件是否完整。");
            try
            {
                using var response = await _http.GetAsync(_endpoint + "/health", startupTimeout.Token);
                if (response.IsSuccessStatusCode) { Diagnostics.Write("translation engine ready: ms=" + timer.ElapsedMilliseconds); return; }
            }
            catch (HttpRequestException) { }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { break; }
            await Task.Delay(250, cancellation);
        }
        StopTranslation();
        throw new InvalidOperationException("本地翻译模型加载超时，请稍后重试。");
    }

    public async Task<string[]> TranslateAsync(string[] texts, CancellationToken cancellation)
    {
        await _gate.WaitAsync(cancellation);
        try { ObjectDisposedException.ThrowIf(_disposed, this); return await TranslateCoreAsync(texts, cancellation); }
        catch { StopTranslation(); throw; }
        finally { _gate.Release(); }
    }
    private async Task<string[]> TranslateCoreAsync(string[] texts, CancellationToken cancellation)
    {
        if (texts.Length == 0) throw new InvalidOperationException("请先选中需要翻译的文字对象。");
        foreach (var text in texts)
        {
            if (text.Length > 24000) throw new InvalidOperationException("选中文字过长，请分段翻译。");
            if (Regex.Split(text, "\\r\\n|\\r|\\n").Any(line => line.Length > 1800))
                throw new InvalidOperationException("单段文字过长，请将该段分行后翻译。");
        }
        LastUsed = DateTime.UtcNow;
        await StartTranslationAsync(cancellation);
        var output = new List<string>();
        foreach (var text in texts)
        {
            if (text.Length > 24000) throw new InvalidOperationException("选中文字过长，请分段翻译。");
            // Preserve Illustrator paragraph boundaries exactly.
            var lines = Regex.Split(text, "(\\r\\n|\\r|\\n)");
            var translated = new StringBuilder();
            foreach (var line in lines)
            {
                cancellation.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(line) || !line.Any(char.IsLetter)) { translated.Append(line); continue; }
                if (line.Length > 1800) throw new InvalidOperationException("单段文字过长，请将该段分行后翻译。");
                var prompt = "将以下文本翻译为英语，注意只需要输出翻译后的结果，不要额外解释。原文已经是英语时保持原文不变：\n\n" + line;
                var request = new { messages = new[] { new { role = "user", content = prompt } },
                    temperature = 0.2, top_p = 0.6, top_k = 20, repeat_penalty = 1.05,
                    max_tokens = Math.Clamp(line.Length * 3, 256, 4096), stream = false };
                using var content = new StringContent(JsonSerializer.Serialize(request), Encoding.UTF8, "application/json");
                HttpResponseMessage response;
                try { response = await _http!.PostAsync(_endpoint + "/v1/chat/completions", content, cancellation); }
                catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
                { StopTranslation(); throw new TimeoutException("翻译计算超时，原文未更改；可以重新点击翻译。"); }
                using var responseScope = response;
                if (!response.IsSuccessStatusCode) throw new InvalidOperationException("本地翻译失败，原文未更改。");
                using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellation));
                var choice = json.RootElement.GetProperty("choices")[0];
                if (choice.TryGetProperty("finish_reason", out var reason) && reason.GetString() == "length")
                    throw new InvalidOperationException("译文长度超限，原文未更改；请分段翻译。");
                var result = choice.GetProperty("message").GetProperty("content").GetString()?.Trim();
                // Hy-MT2 is a fast-thinking model; only final output belongs in AI.
                result = Regex.Replace(result ?? "", @"<think>[\s\S]*?</think>", "").Trim();
                if (string.IsNullOrWhiteSpace(result)) throw new InvalidOperationException("翻译结果为空，原文未更改。");
                translated.Append(Regex.Match(line, @"^\s*").Value);
                translated.Append(result);
                translated.Append(Regex.Match(line, @"\s*$").Value);
            }
            output.Add(translated.ToString());
        }
        LastUsed = DateTime.UtcNow;
        return output.ToArray();
    }

    public async Task<JsonElement> OcrAsync(string path, CancellationToken cancellation, bool outlineLine = false)
    {
        await _gate.WaitAsync(cancellation);
        try { ObjectDisposedException.ThrowIf(_disposed, this); return await OcrCoreAsync(path, cancellation, outlineLine); }
        catch { StopOcr(); throw; }
        finally { _gate.Release(); }
    }
    private async Task<JsonElement> OcrCoreAsync(string path, CancellationToken cancellation, bool outlineLine = false)
    {
        LastUsed = DateTime.UtcNow;
        if (_ocr == null || _ocr.HasExited)
        {
            StopOcr();
            _ocr = Launch(Path.Combine(_root, "runtime", "python", "python.exe"), ["-u", Path.Combine(_root, "assets", "ocr_worker.py")]);
            Diagnostics.Write("ocr engine starting: pid=" + _ocr.Id);
            try { _ocr.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
        }
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(ocrTimeout ?? TimeSpan.FromMinutes(3));
            var command = outlineLine ? "outlineLine" : "ocr";
            await _ocr.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { command, path }).AsMemory(), timeout.Token);
            await _ocr.StandardInput.FlushAsync(timeout.Token);
            var result = await _ocr.StandardOutput.ReadLineAsync(timeout.Token);
            if (result == null) throw new InvalidOperationException("本地文字识别引擎已退出，请重试。");
            using var json = JsonDocument.Parse(result);
            var data = json.RootElement.Clone();
            if (!data.GetProperty("ok").GetBoolean()) throw new InvalidOperationException(data.GetProperty("message").GetString());
            LastUsed = DateTime.UtcNow;
            return data;
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        { StopOcr(); throw new TimeoutException("文字识别计算超时，可以重新点击提取。"); }
        catch { StopOcr(); throw; }
    }

    public OutlineJob OpenOutlineJob(string snapshot) => new(this, snapshot);

    internal sealed class OutlineJob(LocalEngines owner, string snapshot) : IDisposable
    {
        private Process? _worker;
        private bool _disposed;

        public async Task<JsonElement> RunAsync(string command, string? ocr, string? auxiliary,
            CancellationToken cancellation)
        {
            await owner._gate.WaitAsync(cancellation);
            var timer = Stopwatch.StartNew();
            Diagnostics.Write("outline phase started: " + command);
            try
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                ObjectDisposedException.ThrowIf(owner._disposed, owner);
                owner.LastUsed = DateTime.UtcNow;
                _worker ??= owner.Launch(Path.Combine(owner._root, "runtime", "python", "python.exe"),
                    ["-B", "-u", Path.Combine(owner._root, "assets", "outline_worker.py"), "--serve", snapshot]);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                timeout.CancelAfter(TimeSpan.FromMinutes(4));
                var input = JsonSerializer.Serialize(new { command, ocr, auxiliary });
                await _worker.StandardInput.WriteLineAsync(input.AsMemory(), timeout.Token);
                await _worker.StandardInput.FlushAsync(timeout.Token);
                var raw = await _worker.StandardOutput.ReadLineAsync(timeout.Token);
                if (string.IsNullOrWhiteSpace(raw))
                    throw new InvalidOperationException("还文计算没有完成，请重新选择后重试。");
                using var result = JsonDocument.Parse(raw);
                var data = result.RootElement;
                if (!data.GetProperty("ok").GetBoolean())
                    throw new InvalidOperationException(data.GetProperty("message").GetString());
                return data.Clone();
            }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
            {
                Dispose();
                throw new TimeoutException("还文字体匹配超时，请分段选择后重试。");
            }
            catch { Dispose(); throw; }
            finally
            {
                Diagnostics.Write("outline phase ended: " + command + ", ms=" + timer.ElapsedMilliseconds);
                owner._gate.Release();
            }
        }

        public void Dispose()
        {
            _disposed = true;
            Kill(Interlocked.Exchange(ref _worker, null));
        }
    }

    public void ReleaseIdle()
    {
        if (!_gate.Wait(0)) return;
        try { if (DateTime.UtcNow - LastUsed > TimeSpan.FromMinutes(15)) { StopTranslation(); StopOcr(); } }
        finally { _gate.Release(); }
    }
    private void StopTranslation() { lock (_processGate) { Kill(_translation); _translation = null; _http?.Dispose(); _http = null; } }
    private void StopOcr() { lock (_processGate) { Kill(_ocr); _ocr = null; } }
    private static void Kill(Process? process)
    {
        if (process == null) return;
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
        process.Dispose();
    }
    public void Dispose() { lock (_processGate) { _disposed = true; _lifetime?.Dispose(); _lifetime = null; StopTranslation(); StopOcr(); } }
}

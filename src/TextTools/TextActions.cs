using System.IO;
using System.Text;
using System.Text.Json;

namespace IllustratorTextTools;

internal sealed class TextActions(LocalEngines engines)
{
    private readonly IllustratorBridge _ai = new();
    public bool HasOcrResult { get; private set; }
    public bool HasPendingNative => _ai.HasPendingCalls;
    public async Task<JsonElement> LocateAsync(CancellationToken cancellation)
    {
        var lease = OperationLease.Acquire();
        var job = Path.Combine(Path.GetTempPath(), "IllustratorTextTools", Guid.NewGuid().ToString("N"));
        try { Directory.CreateDirectory(job); job = PathIdentity.Resolve(job); } catch { lease.Dispose(); throw; }
        var cancelPath = Path.Combine(job, "cancelled.flag");
        try { RecordFence(cancelPath); } catch { lease.Dispose(); throw; }
        using var registration = cancellation.Register(() => { try { File.WriteAllText(cancelPath, "cancelled"); } catch { } });
        try { return await _ai.CallAsync("locateOutput", new { cancelPath }, cancellation); }
        finally { _ai.CleanupWhenIdle(job); _ai.ReleaseWhenIdle(lease); }
    }
    public async Task<string> RunAsync(string action, Action<string> status, CancellationToken cancellation)
    {
        if (action is not ("translate" or "ocr" or "merge" or "restoreOutline" or "outlineRecord")) throw new InvalidOperationException("未知功能。");
        var lease = OperationLease.Acquire();
        string? token = null;
        var job = Path.Combine(Path.GetTempPath(), "IllustratorTextTools", Guid.NewGuid().ToString("N"));
        try { Directory.CreateDirectory(job); job = PathIdentity.Resolve(job); } catch { lease.Dispose(); throw; }
        var cancelPath = Path.Combine(job, "cancelled.flag");
        try { RecordFence(cancelPath); } catch { lease.Dispose(); throw; }
        void MarkCancelled() { try { File.WriteAllText(cancelPath, "cancelled"); } catch { } }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        EmergencyShutdown.SetOperation(deadline);
        // Translation count is unlimited. Each native/model request still has
        // its own timeout, so healthy large batches do not expire as a whole.
        if (action is "ocr" or "restoreOutline") deadline.CancelAfter(TimeSpan.FromMinutes(15));
        using var registration = deadline.Token.Register(MarkCancelled);
        Diagnostics.Write("action started: " + action);
        try
        {
            if (action == "outlineRecord")
            {
                var capture = await _ai.CallAsync("prepareOutlineRecord", new { cancelPath }, deadline.Token);
                if (!capture.GetProperty("recordable").GetBoolean())
                {
                    if (capture.TryGetProperty("legacy", out var legacy) && legacy.GetBoolean())
                    {
                        token = capture.GetProperty("token").GetString()!;
                        var embeddedFrames = OutlineHistory.EncodeLegacy(capture.GetProperty("references"),
                            capture.GetProperty("documentPath").GetString(), deadline.Token);
                        var embedded = await _ai.CallAsync("embedLegacyHistory", new { token, embeddedFrames, cancelPath }, deadline.Token);
                        token = null;
                        Diagnostics.Write("existing outlines embedded: " + embedded.GetProperty("count").GetInt32());
                        return "";
                    }
                    await _ai.CallAsync("nativeOutline", new { cancelPath }, deadline.Token);
                    Diagnostics.Write("native outline completed without a supported text-history record");
                    return "";
                }
                token = capture.GetProperty("token").GetString()!;
                var record = await OutlineHistory.SaveAsync(capture.GetProperty("frames"), deadline.Token);
                deadline.Token.ThrowIfCancellationRequested();
                await _ai.CallAsync("outlineWithRecord", new
                {
                    token, recordId = record.Id, embeddedFrames = record.EmbeddedFrames, cancelPath
                }, deadline.Token);
                token = null;
                Diagnostics.Write("outline history saved and embedded: " + record.Id);
                return "";
            }
            if (action == "merge")
            {
                await _ai.CallAsync("mergeText", new { cancelPath }, deadline.Token);
                return "";
            }
            if (action == "restoreOutline")
            {
                var vectorPath = Path.Combine(job, "outline-export.ai");
                var capture = await _ai.CallAsync("captureRecorded", new { cancelPath, vectorPath }, deadline.Token);
                token = capture.GetProperty("token").GetString()!;
                Diagnostics.Write("outline targets locked: " + token);
                if (capture.GetProperty("available").GetBoolean())
                {
                    var path = capture.TryGetProperty("documentPath", out var document) ? document.GetString() : null;
                    var originals = OutlineHistory.Read(capture.GetProperty("references"), path, deadline.Token,
                        out var source);
                    if (originals != null)
                    {
                        var restored = await _ai.CallAsync("commitRecorded", new
                        {
                            token, frames = originals, fromDocument = source != OutlineHistory.Source.Local, cancelPath
                        }, deadline.Token);
                        if (restored.GetProperty("restored").GetBoolean())
                        {
                            token = null;
                            LogSkippedRestoreTargets(restored);
                            var origin = source switch
                            {
                                OutlineHistory.Source.Embedded => "embedded",
                                OutlineHistory.Source.Sidecar => "portable",
                                _ => "local"
                            };
                            Diagnostics.Write($"outline restored from {origin} history without OCR");
                            return "";
                        }
                    }
                    capture = await _ai.CallAsync("captureOutlines", new { token, cancelPath }, deadline.Token);
                }
                var snapshot = Path.Combine(job, "outlines.json");
                async Task SaveSnapshotAsync(JsonElement source)
                {
                    await File.WriteAllTextAsync(snapshot, JsonSerializer.Serialize(new {
                        roots = source.GetProperty("roots"), preferredFonts = source.GetProperty("preferredFonts"),
                        vectorPath = source.GetProperty("vectorPath"), fontDirectories = OutlineFontDirectories()
                    }), deadline.Token);
                }
                await SaveSnapshotAsync(capture);
                using var outline = engines.OpenOutlineJob(snapshot);
                var rendered = await outline.RunAsync("prepare", null, null, deadline.Token);
                if (rendered.TryGetProperty("legacyRequired", out var fallback) && fallback.GetBoolean())
                {
                    Diagnostics.Write("outline vector export requires established geometry reader");
                    capture = await _ai.CallAsync("captureOutlines", new { token, cancelPath }, deadline.Token);
                    await SaveSnapshotAsync(capture);
                    rendered = await outline.RunAsync("reload", null, null, deadline.Token);
                }
                var results = new List<object>();
                var ocrFailed = false;
                async Task<JsonElement> ReadOutlineImageAsync(JsonElement path, bool line = false)
                {
                    var full = Path.GetFullPath(path.GetString()!);
                    if (!full.StartsWith(job + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("还文图像路径超出任务目录。");
                    deadline.Token.ThrowIfCancellationRequested();
                    if (!ocrFailed)
                    {
                        try { return await engines.OcrAsync(full, deadline.Token, outlineLine: line); }
                        catch (Exception error) when (error is IOException or TimeoutException or InvalidOperationException or JsonException)
                        {
                            deadline.Token.ThrowIfCancellationRequested();
                            ocrFailed = true;
                            Diagnostics.Write("outline OCR unavailable: " + error.GetType().Name + ", " + error.Message);
                        }
                    }
                    return line
                        ? JsonSerializer.SerializeToElement(new { text = "", score = 0 })
                        : JsonSerializer.SerializeToElement(new { lines = Array.Empty<object>() });
                }

                foreach (var image in rendered.GetProperty("images").EnumerateArray())
                {
                    var ocrTimer = System.Diagnostics.Stopwatch.StartNew();
                    var ocr = await ReadOutlineImageAsync(image.GetProperty("path"));
                    Diagnostics.Write("outline OCR completed: root=" + image.GetProperty("rootIndex").GetInt32() + ", ms=" + ocrTimer.ElapsedMilliseconds);
                    results.Add(new { rootIndex = image.GetProperty("rootIndex").GetInt32(), ocr });
                }
                var ocrPath = Path.Combine(job, "recognized.json");
                await File.WriteAllTextAsync(ocrPath, JsonSerializer.Serialize(new { results }), deadline.Token);
                var repairs = new List<object>();
                if (!ocrFailed)
                {
                    var repairPlan = await outline.RunAsync("refine", ocrPath, job, deadline.Token);
                    foreach (var region in repairPlan.GetProperty("images").EnumerateArray())
                    {
                        if (ocrFailed) break;
                        if (region.TryGetProperty("linePath", out var linePath))
                        {
                            var lineOcr = await ReadOutlineImageAsync(linePath, line: true);
                            var count = lineOcr.GetProperty("text").GetString()!.EnumerateRunes().Count(rune => !Rune.IsWhiteSpace(rune));
                            if (lineOcr.GetProperty("score").GetDouble() >= .78 && count == region.GetProperty("expectedCount").GetInt32())
                            {
                                repairs.Add(new { request = region, lineOcr });
                                continue;
                            }
                        }
                        var ocr = await ReadOutlineImageAsync(region.GetProperty("path"));
                        repairs.Add(new { request = region, ocr });
                    }
                }
                if (repairs.Count != 0)
                {
                    var repairPath = Path.Combine(job, "refined.json");
                    await File.WriteAllTextAsync(repairPath, JsonSerializer.Serialize(new { repairs }), deadline.Token);
                    var repaired = await outline.RunAsync("applyRefinement", ocrPath, repairPath, deadline.Token);
                    await File.WriteAllTextAsync(ocrPath, repaired.GetRawText(), deadline.Token);
                    Diagnostics.Write("outline automatic region retries: " + repairs.Count);
                }
                var cache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "IllustratorTextTools", "font-cache");
                var matched = await outline.RunAsync("match", ocrPath, cache, deadline.Token);
                outline.Dispose();
                Diagnostics.Write("outline font matching: " + matched.GetProperty("fontCandidates").GetRawText());
                Diagnostics.Write("outline match performance: " + JsonSerializer.Serialize(new {
                    elapsed = matched.GetProperty("elapsed"), fontsCompared = matched.GetProperty("fontsCompared"),
                    fontsLoaded = matched.GetProperty("fontsLoaded"), glyphsRendered = matched.GetProperty("glyphsRendered"),
                    cachedFaces = matched.GetProperty("cachedFaces"), fontGroups = matched.GetProperty("fontGroups"),
                    styleSamples = matched.GetProperty("styleSamples"),
                    fontStyles = matched.GetProperty("fontStyles"), facesScanned = matched.GetProperty("facesScanned"),
                    reviewRows = matched.GetProperty("reviewRows"), placeholderCount = matched.GetProperty("placeholderCount"),
                    defaultFontRows = matched.GetProperty("defaultFontRows")
                }));
                deadline.Token.ThrowIfCancellationRequested();
                var committed = await _ai.CallAsync("commitOutlines", new {
                    token, rows = matched.GetProperty("rows"), cancelPath
                }, deadline.Token);
                token = null;
                LogSkippedRestoreTargets(committed);
                try
                {
                    if (committed.TryGetProperty("fontsUsed", out var fonts))
                        File.WriteAllText(Path.Combine(cache, "recent-matches-v1.json"), fonts.GetRawText());
                }
                catch (IOException) { Diagnostics.Write("outline font preference cache unavailable"); }
                catch (UnauthorizedAccessException) { Diagnostics.Write("outline font preference cache unavailable"); }
                return "";
            }
            if (action == "translate")
            {
                status("正在读取选中文字…");
                var capture = await _ai.CallAsync("captureText", new { cancelPath }, deadline.Token);
                token = capture.GetProperty("token").GetString()!;
                var texts = capture.GetProperty("texts").EnumerateArray().Select(x => x.GetString()!).ToArray();
                Diagnostics.Write("translation captured selection: objects=" + texts.Length);
                status("正在翻译为英文…");
                var translated = await engines.TranslateAsync(texts, deadline.Token);
                Diagnostics.Write("translation engine completed: objects=" + translated.Length);
                deadline.Token.ThrowIfCancellationRequested();
                status("正在原位替换…");
                var written = await _ai.CallAsync("commitText", new { token, texts = translated, cancelPath }, deadline.Token);
                token = null;
                return "已原位翻译 " + written.GetProperty("count").GetInt32() + " 处文字";
            }
            if (action == "ocr")
            {
                HasOcrResult = false;
                status("");
                var capture = await _ai.CallAsync("captureImages", new { cancelPath }, deadline.Token);
                token = capture.GetProperty("token").GetString()!;
                var count = capture.GetProperty("count").GetInt32();
                Diagnostics.Write("ocr captured selection: images=" + count);
                var completed = 0; var empty = new List<int>(); var lines = 0; var paragraphs = 0;
                for (var index = 0; index < count; index++)
                {
                    try
                    {
                    deadline.Token.ThrowIfCancellationRequested();
                    var path = Path.Combine(job, "visible-image-" + index + ".png");
                    await _ai.CallAsync("captureImage", new { token, index, path, cancelPath }, deadline.Token);
                    Diagnostics.Write("ocr visible image ready: index=" + (index + 1));
                    var result = await engines.OcrAsync(path, deadline.Token);
                    deadline.Token.ThrowIfCancellationRequested();
                    if (result.GetProperty("lines").GetArrayLength() == 0)
                    { empty.Add(index + 1); Diagnostics.Write("ocr found no text: index=" + (index + 1)); continue; }
                    var written = await _ai.CallAsync("commitImage", new {
                        token, index, lines = result.GetProperty("lines"), height = result.GetProperty("height").GetInt32(), cancelPath
                    }, deadline.Token);
                    lines += written.GetProperty("count").GetInt32();
                    paragraphs += written.GetProperty("paragraphs").GetInt32(); completed++;
                    HasOcrResult = true;
                    Diagnostics.Write("ocr output committed: index=" + (index + 1) + ", lines=" + written.GetProperty("count").GetInt32()
                        + ", groups=" + written.GetProperty("paragraphs").GetInt32() + ", position=" + written.GetProperty("position").GetRawText());
                    }
                    catch (Exception error) when (error is not OperationCanceledException)
                    { throw new InvalidOperationException("第 " + (index + 1) + " 张提取失败；已完成 " + completed + " 张。" + error.Message, error); }
                }
                if (empty.Count > 0) throw new InvalidOperationException("已完成 " + completed + " 张；第 " + string.Join("、", empty) + " 张没有识别到文字。");
                return "已提取 " + lines + " 行 · " + paragraphs + " 组";
            }
            throw new InvalidOperationException("未知功能。");
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        { MarkCancelled(); throw new TimeoutException("本次任务超时，未完成的对象已停止；可以重新选择后重试。"); }
        catch (Exception error) { MarkCancelled(); Diagnostics.Write("action failed: " + action + ", " + error.GetType().Name + ", " + error.Message); throw; }
        finally
        {
            EmergencyShutdown.SetOperation(null);
            if (token != null && !_ai.HasPendingCalls)
                try { await _ai.CallAsync(action is "restoreOutline" or "outlineRecord" ? "discardEdit" : "discard", new { token, cancelPath }); } catch { }
            // Keep cancellation markers until any blocked native call finishes.
            _ai.CleanupWhenIdle(job);
            _ai.ReleaseWhenIdle(lease);
        }
    }
    private static void LogSkippedRestoreTargets(JsonElement result)
    {
        if (result.TryGetProperty("skipped", out var skipped) && skipped.GetInt32() > 0)
            Diagnostics.Write("outline targets removed, locked or edited while running: " + skipped.GetInt32());
    }
    private static string[] OutlineFontDirectories()
    {
        var folders = new List<string>();
        foreach (var process in System.Diagnostics.Process.GetProcessesByName("Illustrator"))
            using (process)
                try
                {
                    var executable = process.MainModule?.FileName;
                    if (executable != null)
                        folders.Add(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(executable)!, "..", "..", "Required", "Fonts")));
                }
                catch (System.ComponentModel.Win32Exception) { }
        var common = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFiles), "Adobe", "Fonts");
        if (Directory.Exists(common)) folders.Add(common);
        return folders.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }
    private static void RecordFence(string cancelPath)
    {
        RecoveryCleanup.Record(cancelPath);
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "IllustratorTextTools");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "active-operation-" + Environment.ProcessId + ".json"),
            JsonSerializer.Serialize(new { pid = Environment.ProcessId, cancelPath }));
    }
}

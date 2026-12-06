using System.IO;
using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace IllustratorTextTools;

internal static class OutlineHistory
{
    private const int LocalLimit = 8 * 1024 * 1024;
    private const int EmbeddedLimit = LocalLimit + 512;
    private const int EncodedLimit = 12 * 1024 * 1024;
    private const string EmbeddedProduct = "IllustratorTextToolsEmbeddedHistory";
    private const int PortableLimit = 32 * 1024 * 1024;
    private const int PortableEntryLimit = 20000;
    private const string PortableProduct = "IllustratorTextToolsPortableHistory";

    private static string Folder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "IllustratorTextTools", "text-history");

    public enum Source { Local, Sidecar, Embedded }

    private readonly record struct Reference(string RecordId, int Index, string Signature);

    public static async Task<(string Id, string[] EmbeddedFrames)> SaveAsync(JsonElement frames,
        CancellationToken cancellation)
    {
        Directory.CreateDirectory(Folder);
        var directory = PathIdentity.Resolve(Folder);
        var id = Guid.NewGuid().ToString("N");
        var path = Path.Combine(directory, id + ".json");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            product = "IllustratorTextToolsOutlineHistory", schema = 1,
            id, recordedAt = DateTimeOffset.Now, frames
        });
        if (bytes.Length > LocalLimit)
            throw new InvalidOperationException("本次转曲记录过大，请分段选择后重试。");
        var embedded = new string[frames.GetArrayLength()];
        for (var i = 0; i < embedded.Length; i++)
        {
            cancellation.ThrowIfCancellationRequested();
            embedded[i] = Encode(id, i, frames[i]);
        }
        await using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write,
            FileShare.None, 64 * 1024, FileOptions.Asynchronous | FileOptions.WriteThrough);
        await stream.WriteAsync(bytes, cancellation);
        await stream.FlushAsync(cancellation);
        stream.Flush(flushToDisk: true);
        return (id, embedded);
    }

    private static string Encode(string id, int index, JsonElement frame)
    {
        using var output = new MemoryStream();
        using (var writer = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
            JsonSerializer.Serialize(writer, new { product = EmbeddedProduct, schema = 1, id, index, frame });
        var text = Convert.ToBase64String(output.GetBuffer(), 0, (int)output.Length);
        if (text.Length > EncodedLimit)
            throw new InvalidOperationException("本次转曲记录过大，请分段选择后重试。");
        return text;
    }

    public static JsonElement[]? Read(JsonElement references, string? documentPath, CancellationToken cancellation,
        out Source source)
    {
        source = Source.Local;
        var history = new Lookup(documentPath);
        var frames = new List<JsonElement>();
        foreach (var reference in references.EnumerateArray())
        {
            cancellation.ThrowIfCancellationRequested();
            if (ReadReference(reference) is not { } key) return null;
            if (TryReadEmbedded(reference, key, cancellation, out var frame))
                source = Source.Embedded;
            else
            {
                if (!history.Find(key, out frame, out var portable)) return null;
                if (portable && source == Source.Local) source = Source.Sidecar;
            }
            frames.Add(frame);
        }
        return frames.ToArray();
    }

    public static string?[] EncodeLegacy(JsonElement references, string? documentPath, CancellationToken cancellation)
    {
        var history = new Lookup(documentPath);
        var output = new string?[references.GetArrayLength()];
        var i = 0;
        foreach (var reference in references.EnumerateArray())
        {
            cancellation.ThrowIfCancellationRequested();
            if (ReadReference(reference) is { } key && !TryReadEmbedded(reference, key, cancellation, out _) &&
                history.Find(key, out var frame, out _))
                output[i] = Encode(key.RecordId, key.Index, frame);
            i++;
        }
        return output;
    }

    private static bool TryReadEmbedded(JsonElement reference, Reference key, CancellationToken cancellation,
        out JsonElement frame)
    {
        frame = default;
        if (!reference.TryGetProperty("embedded", out var value) || value.ValueKind != JsonValueKind.String ||
            value.GetString() is not { Length: > 0 and <= EncodedLimit } data)
            return false;
        try
        {
            using var input = new MemoryStream(Convert.FromBase64String(data), writable: false);
            using var inflater = new GZipStream(input, CompressionMode.Decompress);
            using var buffer = new MemoryStream();
            var chunk = new byte[64 * 1024];
            int read;
            while ((read = inflater.Read(chunk)) != 0)
            {
                cancellation.ThrowIfCancellationRequested();
                if (buffer.Length + read > EmbeddedLimit) return false;
                buffer.Write(chunk, 0, read);
            }
            using var json = JsonDocument.Parse(buffer.GetBuffer().AsMemory(0, (int)buffer.Length),
                new JsonDocumentOptions { MaxDepth = 24 });
            var packet = json.RootElement;
            if (!IsRecord(packet, EmbeddedProduct) ||
                !packet.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String ||
                !id.ValueEquals(key.RecordId) ||
                !packet.TryGetProperty("index", out var index) || index.ValueKind != JsonValueKind.Number ||
                !index.TryGetInt32(out var number) || number != key.Index ||
                !packet.TryGetProperty("frame", out var result) || result.ValueKind != JsonValueKind.Object)
                return false;
            frame = result.Clone();
            return true;
        }
        catch (Exception error) when (error is FormatException or InvalidDataException or JsonException)
        {
            Diagnostics.Write("embedded outline history unavailable: " + error.GetType().Name);
            return false;
        }
    }

    private static Reference? ReadReference(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object ||
            !value.TryGetProperty("recordId", out var idValue) || idValue.ValueKind != JsonValueKind.String ||
            !value.TryGetProperty("index", out var indexValue) || indexValue.ValueKind != JsonValueKind.Number ||
            !indexValue.TryGetInt32(out var index) || index < 0 || index >= 500 ||
            !value.TryGetProperty("signature", out var signatureValue) || signatureValue.ValueKind != JsonValueKind.String)
            return null;
        var id = idValue.GetString()!;
        var signature = signatureValue.GetString()!;
        return Regex.IsMatch(id, @"\A[0-9a-f]{32}\z") && Regex.IsMatch(signature, @"\A[0-9a-f]{8}\z")
            ? new Reference(id, index, signature) : null;
    }

    private static JsonDocument? OpenRecord(string path, int limit)
    {
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists || file.Attributes.HasFlag(FileAttributes.ReparsePoint)) return null;
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (input.Length > limit) return null;
            return JsonDocument.Parse(input, new JsonDocumentOptions { MaxDepth = 24 });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            Diagnostics.Write("outline history unavailable: " + error.GetType().Name);
            return null;
        }
    }

    private static bool IsRecord(JsonElement data, string product) =>
        data.ValueKind == JsonValueKind.Object &&
        data.TryGetProperty("product", out var name) && name.ValueKind == JsonValueKind.String &&
        name.ValueEquals(product) && data.TryGetProperty("schema", out var schema) &&
        schema.ValueKind == JsonValueKind.Number && schema.TryGetInt32(out var version) && version == 1;

    private sealed class Lookup(string? documentPath)
    {
        private readonly Dictionary<string, JsonElement> _local = new(StringComparer.Ordinal);
        private Dictionary<Reference, JsonElement>? _portable;

        public bool Find(Reference key, out JsonElement frame, out bool portable)
        {
            portable = false;
            if (!_local.TryGetValue(key.RecordId, out var frames))
            {
                using var file = OpenRecord(Path.Combine(Folder, key.RecordId + ".json"), LocalLimit);
                if (file is not null && IsRecord(file.RootElement, "IllustratorTextToolsOutlineHistory") &&
                    file.RootElement.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String &&
                    id.ValueEquals(key.RecordId) && file.RootElement.TryGetProperty("frames", out var source) &&
                    source.ValueKind == JsonValueKind.Array)
                    frames = source.Clone();
                _local.Add(key.RecordId, frames);
            }
            if (frames.ValueKind == JsonValueKind.Array && key.Index < frames.GetArrayLength())
            {
                frame = frames[key.Index];
                if (frame.ValueKind == JsonValueKind.Object) return true;
            }
            _portable ??= ReadPortable();
            portable = _portable.TryGetValue(key, out frame);
            return portable;
        }

        private Dictionary<Reference, JsonElement> ReadPortable()
        {
            var result = new Dictionary<Reference, JsonElement>();
            if (string.IsNullOrEmpty(documentPath) || !Path.IsPathFullyQualified(documentPath)) return result;
            using var file = OpenRecord(documentPath + ".还文记录.json", PortableLimit);
            if (file is null || !IsRecord(file.RootElement, PortableProduct) ||
                !file.RootElement.TryGetProperty("entries", out var entries) ||
                entries.ValueKind != JsonValueKind.Array || entries.GetArrayLength() > PortableEntryLimit)
                return result;
            foreach (var entry in entries.EnumerateArray())
            {
                if (ReadReference(entry) is not { } key || !entry.TryGetProperty("frame", out var frame) ||
                    frame.ValueKind != JsonValueKind.Object)
                    continue;
                if (!result.TryAdd(key, frame.Clone()))
                {
                    Diagnostics.Write("duplicate portable history reference");
                    result.Clear();
                    return result;
                }
            }
            return result;
        }
    }
}
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Meetu;

// TinyASR C API v10. The model lives for the recording, but each clip has its own decoder and VAD state.
internal sealed class TinyAsrSpeechEngine : ISpeechEngine
{
    private readonly Lock gate = new();
    private nint models;

    public TinyAsrSpeechEngine(string modelPath, string vadPath, int threads)
    {
        if (tinyasr_version() != 10) throw new InvalidDataException("Incompatible TinyASR runtime.");
        var asr = ReadAsset(modelPath, 38_257_705);
        var vad = ReadAsset(vadPath, 2_204_103);
        models = tinyasr_load(asr, (nuint)asr.Length, vad, (nuint)vad.Length, 0, 0);
        if (models == 0) throw new InvalidDataException("Cannot load the TinyASR speech model or detector.");
        tinyasr_set_threads(models, (uint)threads);
    }

    // Expand only the pinned sizes in memory. Never unpack to the installation or a shared temp folder.
    private static byte[] ReadAsset(string path, int size)
    {
        LocalPath.Require(path);
        using var file = File.OpenRead(path);
        using var gzip = new GZipStream(file, CompressionMode.Decompress);
        var bytes = new byte[size];
        gzip.ReadExactly(bytes);
        if (gzip.ReadByte() != -1) throw new InvalidDataException("Unexpected TinyASR asset size.");
        return bytes;
    }

    public Task<IReadOnlyList<TranscriptSegment>> TranscribeAsync(float[] audio, CancellationToken cancellationToken) =>
        Task.Run(() => Transcribe(audio, cancellationToken), cancellationToken);

    private IReadOnlyList<TranscriptSegment> Transcribe(float[] audio, CancellationToken cancellationToken)
    {
        // A native file borrows the model until file_free, including when a deadline expires.
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(models == 0, this);
            cancellationToken.ThrowIfCancellationRequested();
            var file = tinyasr_file_new(models, "en", 0, 0, 0);
            if (file == 0) throw new InvalidDataException("TinyASR could not start English recognition.");
            try
            {
                tinyasr_file_push(file, audio, (nuint)audio.Length);
                tinyasr_file_finish(file);
                var segments = new List<TranscriptSegment>();
                while (true)
                {
                    // There is no mid-piece abort. Discard an expired result before reading or committing any words.
                    cancellationToken.ThrowIfCancellationRequested();
                    var piece = tinyasr_file_next(file);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (piece == 0) return segments;
                    // The next native call invalidates this UTF-8 buffer.
                    var segment = ParsePiece(Marshal.PtrToStringUTF8(piece)!, audio.Length / 16000.0);
                    if (segment is not null) segments.Add(segment);
                }
            }
            finally { tinyasr_file_free(file); }
        }
    }

    internal static TranscriptSegment? ParsePiece(string json, double duration)
    {
        using var document = JsonDocument.Parse(json);
        var words = document.RootElement;
        if (words.GetArrayLength() == 0) return null;
        var text = new StringBuilder();
        foreach (var word in words.EnumerateArray())
        {
            if (text.Length > 0 && !(word.TryGetProperty("join", out var join) && join.GetBoolean())) text.Append(' ');
            text.Append(word.GetProperty("text").GetString());
        }
        // The last partial frame is padded to 40 ms, even on a very short stop fragment.
        var start = Math.Clamp(words[0].GetProperty("start").GetDouble(), 0, duration);
        var end = Math.Clamp(words[words.GetArrayLength() - 1].GetProperty("end").GetDouble(), start, duration);
        return new TranscriptSegment(start, end, text.ToString());
    }

    public ValueTask DisposeAsync()
    {
        lock (gate)
        {
            if (models != 0) tinyasr_free(models);
            models = 0;
        }
        return ValueTask.CompletedTask;
    }

    private const string Library = "tinyasr.dll";

    [DllImport(Library)] private static extern uint tinyasr_version();
    [DllImport(Library)] private static extern nint tinyasr_load(byte[] asr, nuint asrLength, byte[] vad, nuint vadLength, nint error, nuint errorLength);
    [DllImport(Library)] private static extern void tinyasr_set_threads(nint models, uint threads);
    [DllImport(Library)] private static extern void tinyasr_free(nint models);
    [DllImport(Library)] private static extern nint tinyasr_file_new(nint models, [MarshalAs(UnmanagedType.LPUTF8Str)] string language, uint beam, nint error, nuint errorLength);
    [DllImport(Library)] private static extern void tinyasr_file_push(nint file, float[] audio, nuint samples);
    [DllImport(Library)] private static extern void tinyasr_file_finish(nint file);
    [DllImport(Library)] private static extern nint tinyasr_file_next(nint file);
    [DllImport(Library)] private static extern void tinyasr_file_free(nint file);
}

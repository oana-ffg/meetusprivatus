using System.Globalization;
using System.Text.Json;

namespace Meetu.IssueReporting;

// Builds the preview from an allowlist. Raw status strings, errors and metadata never become diagnostic text.
public static class ReportDiagnostics
{
    public static string Create(string appVersion, string os, IReadOnlyCollection<string> whisperModelNames,
        string? configuredWhisperModel, JsonElement latestStatus, JsonElement sessionMetadata, bool workerRunning)
    {
        var lines = new List<string> { $"App version: {appVersion}", $"OS: {os}" };
        if (whisperModelNames.Contains(configuredWhisperModel))
            lines.Add($"Configured Whisper model: {configuredWhisperModel}");
        var sessionModel = ReadString(sessionMetadata, "SpeechModel");
        if (whisperModelNames.Contains(sessionModel))
            lines.Add($"Latest session Whisper model: {sessionModel}");

        AddMeasurement(lines, sessionMetadata, "CaptureSeconds", "Capture duration (s)");
        AddMeasurement(lines, latestStatus, "OldestAudioSeconds", "Oldest queued transcription (s)");
        var capture = Property(sessionMetadata, "CaptureDiagnostics");
        AddMeasurement(lines, capture, "MaximumAssemblyMilliseconds", "Longest capture assembly (ms)");
        AddMeasurement(lines, capture, "MaximumTranscriptCommitMilliseconds", "Longest transcript commit (ms)");

        var sources = Property(capture, "Sources");
        if (sources.ValueKind == JsonValueKind.Array)
        {
            foreach (var sourceName in new[] { "Local", "Remote" })
            {
                foreach (var source in sources.EnumerateArray())
                {
                    if (ReadString(source, "Source") != sourceName) continue;
                    var label = sourceName == "Local" ? "Mic" : "Playback";
                    AddMeasurement(lines, source, "MaximumAudioArrivalMilliseconds", $"{label} longest capture interval (ms)");
                    AddCount(lines, source, "Discontinuities", $"{label} capture discontinuities");
                    AddCount(lines, source, "EstimatedAudioPackets", $"{label} estimated timestamps");
                    break;
                }
            }
        }

        // These are category counts for the latest status record only; the raw error may contain private data.
        var state = ReadString(latestStatus, "State");
        if (state is "Starting" or "Capturing" or "Finishing" or "Complete" or "Failed" or "Interrupted")
        {
            var interrupted = state == "Interrupted" || (!workerRunning && state is ("Starting" or "Capturing" or "Finishing"));
            lines.Add($"Latest session failure count: {(state == "Failed" ? 1 : 0)}");
            lines.Add($"Latest session interruption count: {(interrupted ? 1 : 0)}");
        }

        // The small set of bounded numbers and packaged model names fits the protocol cap by construction.
        return string.Join('\n', lines);
    }

    private static JsonElement Property(JsonElement parent, string name) =>
        parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var value) ? value : default;

    private static string? ReadString(JsonElement parent, string name)
    {
        var value = Property(parent, name);
        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private static void AddMeasurement(List<string> lines, JsonElement parent, string name, string label)
    {
        var value = Property(parent, name);
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) && double.IsFinite(number) && number >= 0)
            lines.Add($"{label}: {number.ToString("0.###", CultureInfo.InvariantCulture)}");
    }

    private static void AddCount(List<string> lines, JsonElement parent, string name, string label)
    {
        var value = Property(parent, name);
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) && number >= 0)
            lines.Add($"{label}: {number.ToString(CultureInfo.InvariantCulture)}");
    }
}

using System.Text.Json;
using Meetu.IssueReporting;
using Xunit;

namespace Meetu.IssueReporting.Tests;

public sealed class ReportDiagnosticsTests
{
    [Fact]
    public void ProjectsOnlyAllowlistedValuesFromStatusAndSessionMetadata()
    {
        using var status = JsonDocument.Parse("""
            {
              "State": "Failed",
              "Error": "token SECRET /Users/Alice/private",
              "SessionDirectory": "C:\\Users\\Alice\\meetings",
              "OldestAudioSeconds": 6.25,
              "PendingBytes": 99322,
              "Transcript": "private spoken text"
            }
            """);
        using var session = JsonDocument.Parse("""
            {
              "StartedUtc": "2026-03-03T11:00:04Z",
              "MicrophoneId": "MIC-123",
              "PlaybackId": "PLAYBACK-987",
              "DeviceName": "Alice's Headset",
              "SpeechModel": "Whisper small.en",
              "CaptureSeconds": 60.25,
              "ParticipantNames": ["Alice"],
              "Summary": "private meeting summary",
              "Audio": "raw audio",
              "CaptureDiagnostics": {
                "MaximumAssemblyMilliseconds": 8.5,
                "MaximumTranscriptCommitMilliseconds": 71,
                "Sources": [
                  { "Source": "Local", "Discontinuities": 2, "EstimatedAudioPackets": 3,
                    "MaximumAudioArrivalMilliseconds": 4.25, "DiscontinuityEvents": ["private event"] },
                  { "Source": "Remote", "Discontinuities": 1, "EstimatedAudioPackets": 0 },
                  { "Source": "USER-PC\\ALICE", "Discontinuities": 999 }
                ]
              }
            }
            """);
        var preview = ReportDiagnostics.Create("0.2.0", "Windows 11 (X64)", ["Whisper base.en", "Whisper small.en"],
            "Whisper base.en", status.RootElement, session.RootElement, workerRunning: false);

        Assert.Equal("""
            App version: 0.2.0
            OS: Windows 11 (X64)
            Configured transcription model: Whisper base.en
            Latest session transcription model: Whisper small.en
            Capture duration (s): 60.25
            Oldest queued transcription (s): 6.25
            Longest capture assembly (ms): 8.5
            Longest transcript commit (ms): 71
            Mic longest capture interval (ms): 4.25
            Mic capture discontinuities: 2
            Mic estimated timestamps: 3
            Playback capture discontinuities: 1
            Playback estimated timestamps: 0
            Latest session failure count: 1
            Latest session interruption count: 0
            """, preview);
    }

    [Fact]
    public void OmitsUnknownModelsAndRejectsUnexpectedMeasurementTypes()
    {
        using var status = JsonDocument.Parse("""{ "State": "Capturing", "OldestAudioSeconds": "ALICE" }""");
        using var session = JsonDocument.Parse("""
            {
              "CaptureSeconds": -1,
              "SpeechModel": "C:\\Users\\Alice\\custom.bin",
              "CaptureDiagnostics": { "MaximumAssemblyMilliseconds": 1e500 }
            }
            """);
        var preview = ReportDiagnostics.Create("1.0", "Windows 11 (X64)", ["Whisper tiny.en"],
            "token=abc", status.RootElement, session.RootElement, workerRunning: false);

        Assert.Equal("""
            App version: 1.0
            OS: Windows 11 (X64)
            Latest session failure count: 0
            Latest session interruption count: 1
            """, preview);
    }
}

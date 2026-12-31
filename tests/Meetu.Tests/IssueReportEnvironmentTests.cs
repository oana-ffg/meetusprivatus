using Meetu.App;
using Xunit;

namespace Meetu.Tests;

public sealed class IssueReportEnvironmentTests
{
    [Theory]
    [InlineData("v1.2", "1.2")]
    [InlineData("V1.2-preview+build", "1.2-preview")]
    [InlineData("vv1.2", "v1.2")]
    [InlineData("", "2.3.4.5")]
    [InlineData(null, "2.3.4.5")]
    public void NormalizesTheInformationalVersionOrUsesTheAssemblyVersion(string? informationalVersion, string expected)
    {
        Assert.Equal(expected, IssueReportEnvironment.FormatAppVersion(informationalVersion, new Version(2, 3, 4, 5)));
    }

    [Fact]
    public void DiagnosticsReadStatusAndSessionFilesAndExcludePrivateMetadata()
    {
        using var root = new TestDirectory();
        var paths = new StatePaths(Path.Combine(root.Path, "state"));
        var session = Directory.CreateDirectory(Path.Combine(root.Path, "meetings", "synthetic-session")).FullName;
        JsonFiles.Write(paths.ConfigFile, new AppConfig { SpeechModelId = SpeechModels.TinyAsrId });
        JsonFiles.Write(paths.StatusFile, new
        {
            State = "Failed",
            SessionDirectory = session,
            OldestAudioSeconds = 6.25,
            PendingBytes = 99322,
            Error = @"Access denied to C:\Users\Quinn\Documents\Private meeting\local.txt",
            Transcript = "Please move the acquisition discussion to Friday."
        });
        JsonFiles.Write(Path.Combine(session, SessionMetadata.FileName), new
        {
            State = "Failed",
            StartedUtc = new DateTimeOffset(2026, 3, 3, 11, 0, 4, TimeSpan.Zero),
            MicrophoneId = "{0.0.1.00000000}.{f6196d16-71da-4b6a-92e1-1b22bde4f726}",
            PlaybackId = "{0.0.0.00000000}.{f1e26742-d719-4a1b-97fb-fca20a67f586}",
            DeviceName = "Quinn's Bluetooth Headset",
            SpeechModel = "Whisper small.en",
            CaptureSeconds = 60.25,
            Error = "Audio endpoint Quinn's Bluetooth Headset disconnected.",
            Summary = "Quinn will review the confidential staffing plan.",
            CaptureDiagnostics = new
            {
                MaximumAssemblyMilliseconds = 8.5,
                Sources = new[]
                {
                    new { Source = "Local", Discontinuities = 2, DiscontinuityEvents = new[] { "Capture device Quinn's Bluetooth Headset restarted." } },
                    new { Source = @"QUINN-PC\Quinn", Discontinuities = 999, DiscontinuityEvents = Array.Empty<string>() }
                }
            }
        });

        var diagnostics = IssueReportEnvironment.ReadDiagnostics(paths);

        Assert.Equal($"""
            App version: {IssueReportEnvironment.AppVersion}
            OS: {IssueReportEnvironment.Os}
            Configured transcription model: Telegram TinyASR
            Latest session transcription model: Whisper small.en
            Capture duration (s): 60.25
            Oldest queued transcription (s): 6.25
            Longest capture assembly (ms): 8.5
            Mic capture discontinuities: 2
            Latest session failure count: 1
            Latest session interruption count: 0
            """.ReplaceLineEndings("\r\n"), diagnostics);
    }
}

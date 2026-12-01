using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using Meetu.IssueReporting;

namespace Meetu.App;

internal static class IssueReportEnvironment
{
    internal static string AppVersion { get; } = ReadAppVersion(typeof(EntryPoint).Assembly);

    internal static string Os { get; } = $"Windows {Environment.OSVersion.Version} ({RuntimeInformation.OSArchitecture})";

    private static string ReadAppVersion(Assembly assembly)
    {
        var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+', 2)[0]
            ?? assembly.GetName().Version?.ToString() ?? "";
        return version.Length > 0 && version[0] is 'v' or 'V' ? version[1..] : version;
    }

    internal static string ReadDiagnostics(StatePaths paths)
    {
        var whisperNames = SpeechModels.All.Where(model => model.Engine == SpeechEngine.Whisper).Select(model => model.Name).ToArray();
        LocalPath.Require(paths.ConfigFile);
        var config = paths.LoadConfig();
        var status = ReadMetadata(paths.StatusFile);
        JsonElement session = default;
        if (status.ValueKind == JsonValueKind.Object && status.TryGetProperty(nameof(SessionStatus.SessionDirectory), out var directory) &&
            directory.ValueKind == JsonValueKind.String && directory.GetString() is { Length: > 0 } sessionDirectory)
            session = ReadMetadata(Path.Combine(sessionDirectory, SessionMetadata.FileName));

        return ReportDiagnostics.Create(AppVersion, Os, whisperNames, config.SelectedSpeechModel?.Name, status, session,
            RecordingControl.IsWorkerRunning(paths)).ReplaceLineEndings("\r\n");
    }

    private static JsonElement ReadMetadata(string path)
    {
        LocalPath.Require(path);
        return File.Exists(path) ? JsonFiles.Read<JsonElement>(path) : default;
    }
}

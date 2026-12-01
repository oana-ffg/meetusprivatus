using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using Meetu.IssueReporting;

namespace Meetu.App;

internal static class IssueReportProcess
{
    internal static ProcessStartInfo CreateStartInfo()
    {
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "meetus.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8
        };
        start.ArgumentList.Add("report-issue");
        return start;
    }

    internal static async Task<ReportResult> SendAsync(ReportSubmission submission, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var child = Process.Start(CreateStartInfo()) ?? throw new InvalidOperationException("Could not start the issue report helper.");
        return await ExchangeAsync(child, submission, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<ReportResult> ExchangeAsync(Process child, ReportSubmission submission, CancellationToken cancellationToken)
    {
        try
        {
            var request = JsonSerializer.Serialize(submission);
            await child.StandardInput.WriteLineAsync(request.AsMemory(), cancellationToken).ConfigureAwait(false);
            await child.StandardInput.FlushAsync(cancellationToken).ConfigureAwait(false);
            var response = await child.StandardOutput.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            await child.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            if (child.ExitCode != 0 || response is null)
                throw new IOException("The issue report helper exited without a result.");
            return JsonSerializer.Deserialize<ReportResult>(response) ??
                throw new JsonException("The issue report helper returned an empty result.");
        }
        finally
        {
            // Don't leave a child submitting after cancellation or an IPC failure.
            if (!child.HasExited)
            {
                try { child.Kill(); }
                catch (InvalidOperationException) when (child.HasExited) { /* It exited while we cancelled. */ }
                await child.WaitForExitAsync().ConfigureAwait(false);
            }
        }
    }
}

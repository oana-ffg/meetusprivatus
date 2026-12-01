using System.Text;
using System.Text.Json;
using Meetu.IssueReporting;

namespace Meetu;

// The report helper does not initialize StatePaths or read any app files. The reviewed payload comes over a private pipe.
internal static class IssueReportCommand
{
    internal static async Task<int> RunAsync()
    {
        try
        {
            using var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false, true));
            var request = await input.ReadLineAsync();
            if (request is null || JsonSerializer.Deserialize<ReportSubmission>(request) is not { Details: not null } submission)
                return Program.UnknownCommandExitCode;

            using var lifetime = new CancellationTokenSource();
            using var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30), MaxResponseContentBufferSize = 65_536 };
            // The desktop app holds stdin open for the duration. EOF cancels work if it goes away.
            // Console pipes can block in a synchronous Windows read; don't join this reader on success.
            var parentExit = Task.Run(() => WatchInput(input));
            var sending = new IssueIntakeClient(http).SubmitAsync(submission, lifetime.Token);
            if (await Task.WhenAny(parentExit, sending) == parentExit)
            {
                await lifetime.CancelAsync();
                await sending;
                return 1;
            }

            await Console.Out.WriteLineAsync(JsonSerializer.Serialize(await sending));
            return 0;
        }
        catch (OperationCanceledException)
        {
            return 1; // Parent cancelled or exited.
        }
        catch (Exception exception) when (exception is IOException or JsonException or DecoderFallbackException)
        {
            // The desktop app reports a helper failure. Never print the input or an exception that may quote it.
            return Program.UnhandledFailureExitCode;
        }
    }

    private static void WatchInput(StreamReader input)
    {
        try { _ = input.Read(); }
        catch (IOException) { /* A broken pipe is also treated as a parent exit. */ }
        catch (ObjectDisposedException) { /* The submission finished and closed stdin. */ }
    }
}

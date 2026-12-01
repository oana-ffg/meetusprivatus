using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Meetu.App;
using Meetu.IssueReporting;
using Xunit;

namespace Meetu.Tests;

public sealed class IssueReportProcessTests
{
    [Fact]
    public async Task HelperReturnsAValidationResultOverItsPrivatePipesWithoutNetwork()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var invalid = new ReportSubmission(Guid.Empty,
            new ReportDetails("0.2.0", "Windows 11 x64", null, "", null, false, null), DateTimeOffset.UtcNow);
        var result = await IssueReportProcess.SendAsync(invalid, timeout.Token);
        Assert.Equal(ReportStatus.InvalidReport, result.Status);
    }

    [Fact]
    public async Task ClosingStdinStopsTheHelperDuringARequest()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var proxy = new TcpListener(IPAddress.Loopback, 0);
        proxy.Start();
        using var child = StartHelper(proxy);
        try
        {
            await child.StandardInput.WriteLineAsync(JsonSerializer.Serialize(ChallengeOnlySubmission()).AsMemory(), timeout.Token);
            await child.StandardInput.FlushAsync(timeout.Token);
            using var connection = await proxy.AcceptTcpClientAsync(timeout.Token);
            await AssertChallengeTunnelAsync(connection, timeout.Token);
            child.StandardInput.Close();
            await child.WaitForExitAsync(timeout.Token);
            Assert.Equal(1, child.ExitCode);
            Assert.Equal("", await child.StandardOutput.ReadToEndAsync(timeout.Token));
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill();
                await child.WaitForExitAsync();
            }
        }
    }

    [Fact]
    public async Task CancellingTheParentWaitStopsTheHelperDuringARequest()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        using var proxy = new TcpListener(IPAddress.Loopback, 0);
        proxy.Start();
        using var child = StartHelper(proxy);
        var exchange = IssueReportProcess.ExchangeAsync(child, ChallengeOnlySubmission(), cancellation.Token);
        try
        {
            using var connection = await proxy.AcceptTcpClientAsync(timeout.Token);
            await AssertChallengeTunnelAsync(connection, timeout.Token);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => exchange);
            Assert.True(child.HasExited);
        }
        finally
        {
            cancellation.Cancel();
            await child.WaitForExitAsync(timeout.Token);
        }
    }

    private static ReportSubmission ChallengeOnlySubmission()
    {
        const int protocolBodyLimit = 65_536;
        var submission = new ReportSubmission(Guid.NewGuid(),
            new ReportDetails("0.2.0", "Windows 11 x64", null, new string('\u0001', 4000), null, true, ""),
            DateTimeOffset.UtcNow);
        // Fill the client-side limit with the form alone so adding any challenge token makes a POST impossible.
        var padding = protocolBodyLimit - ReportPayload.Serialize(submission, "", "").Length;
        submission = submission with { Details = ReportPayload.Validate(submission.Details with { Logs = new string('x', padding) }) };
        Assert.Equal(protocolBodyLimit, ReportPayload.Serialize(submission, "", "").Length);
        Assert.Throws<ReportValidationException>(() => ReportPayload.Serialize(submission, "a", "0"));
        return submission;
    }

    private static async Task AssertChallengeTunnelAsync(TcpClient connection, CancellationToken cancellationToken)
    {
        using var request = new StreamReader(connection.GetStream(), leaveOpen: true);
        var connect = await request.ReadLineAsync(cancellationToken);
        Assert.StartsWith("CONNECT issue-intake.firefungames.workers.dev:443 HTTP/", connect);
        // Leave the connection open with no reply while the caller exercises cancellation.
    }

    private static Process StartHelper(TcpListener proxy)
    {
        var start = IssueReportProcess.CreateStartInfo();
        // The helper waits for an HTTPS tunnel to a local proxy that never forwards traffic.
        start.Environment.Remove("https_proxy");
        start.Environment.Remove("NO_PROXY");
        start.Environment.Remove("no_proxy");
        start.Environment["HTTPS_PROXY"] = $"http://{proxy.LocalEndpoint}";
        return Process.Start(start) ?? throw new InvalidOperationException("Could not start the issue report helper.");
    }
}

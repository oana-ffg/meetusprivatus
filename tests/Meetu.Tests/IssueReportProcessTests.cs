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
            await child.StandardInput.WriteLineAsync(JsonSerializer.Serialize(ValidSubmission()).AsMemory(), timeout.Token);
            await child.StandardInput.FlushAsync(timeout.Token);
            using var connection = await proxy.AcceptTcpClientAsync(timeout.Token);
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
        var exchange = IssueReportProcess.ExchangeAsync(child, ValidSubmission(), cancellation.Token);
        try
        {
            using var connection = await proxy.AcceptTcpClientAsync(timeout.Token);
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

    private static ReportSubmission ValidSubmission() =>
        new(Guid.NewGuid(), new ReportDetails("0.2.0", "Windows 11 x64", null, "Synthetic report.", null, false, null),
            DateTimeOffset.UtcNow);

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

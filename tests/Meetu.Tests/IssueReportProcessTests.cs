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
}

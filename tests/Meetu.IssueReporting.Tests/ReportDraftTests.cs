using Meetu.IssueReporting;
using Xunit;

namespace Meetu.IssueReporting.Tests;

public sealed class ReportDraftTests
{
    [Fact]
    public void StartsWithDiagnosticsOffAndCopiesOnlyThePublicFallbackFields()
    {
        var draft = new ReportDraft("1.2.3", "Windows 11 x64")
        {
            Summary = "Sound issue", Message = "Playback was missing.", ReplyTo = "private@example.org", Diagnostics = "reviewed diagnostic text"
        };
        Assert.False(draft.IncludeLogs);
        Assert.Null(draft.Prepare(out var submission));
        Assert.False(submission.Details.IncludeLogs);
        Assert.Null(submission.Details.Logs);
        draft.IncludeLogs = true;
        Assert.Null(draft.Prepare(out var withLogs));
        Assert.Equal("reviewed diagnostic text", withLogs.Details.Logs);
        Assert.Equal($"""
            Project: meetusprivatus
            Version: 1.2.3
            OS: Windows 11 x64
            Report ID: {withLogs.ReportId:D}

            Summary: Sound issue
            Playback was missing.
            """, draft.CopyReportText());
    }

    [Fact]
    public void KeepsTheSameIdAndFirstAttemptTimeForUnchangedOrRestoredDetails()
    {
        var clock = new TestClock();
        var draft = new ReportDraft("1.0", "Windows", clock) { Message = "Report" };
        Assert.Null(draft.Prepare(out var first));
        clock.Now = clock.Now.AddMinutes(4);
        draft.Message = "  Report ";
        Assert.Null(draft.Prepare(out var retry));
        Assert.Equal(first, retry);
        draft.Message = "Separate report";
        Assert.Null(draft.Prepare(out var edited));
        Assert.NotEqual(first.ReportId, edited.ReportId);
        Assert.Equal(clock.Now, edited.FirstAttemptAt);
        draft.Message = "Report";
        Assert.Null(draft.Prepare(out var restored));
        Assert.Equal(first, restored);
    }

    [Fact]
    public void RetryAfterBlocksSendingEvenIfTheUserEditsTheDraft()
    {
        var clock = new TestClock();
        var draft = new ReportDraft("1.0", "Windows", clock) { Message = "Report" };
        Assert.Null(draft.Prepare(out var first));
        var retryAt = clock.Now.AddSeconds(30);
        draft.RecordResult(first, new(ReportStatus.ReportPending, retryAt));
        draft.Summary = "Edit while waiting";
        Assert.Equal(new ReportResult(ReportStatus.RateLimited, retryAt), draft.Prepare(out _));
        clock.Now = retryAt;
        draft.Summary = "";
        Assert.Null(draft.Prepare(out var retry));
        Assert.Equal(first, retry);
    }

    [Fact]
    public void ConflictAndExpiredAttemptsDoNotSilentlyGetANewId()
    {
        var clock = new TestClock();
        var draft = new ReportDraft("1.0", "Windows", clock) { Message = "Original report" };
        Assert.Null(draft.Prepare(out var first));
        draft.RecordResult(first, new(ReportStatus.ReportIdConflict));
        Assert.Equal(ReportStatus.ReportIdConflict, draft.Prepare(out var conflict)?.Status);
        Assert.Equal(first, conflict);
        clock.Now = clock.Now.AddHours(23);
        Assert.Equal(ReportStatus.RetryWindowExpired, draft.Prepare(out var expired)?.Status);
        Assert.Equal(first, expired);
        Assert.Contains(first.ReportId.ToString(), draft.CopyReportText());
        draft.Message = "Separate report";
        Assert.Null(draft.Prepare(out var separate));
        Assert.NotEqual(first.ReportId, separate.ReportId);
    }

    [Theory]
    [InlineData(ReportStatus.ReportIdConflict)]
    [InlineData(ReportStatus.RetryWindowExpired)]
    public void StartsASeparateReportWithTheExactSameDetailsAndPreservesRetryAfter(ReportStatus blocked)
    {
        var clock = new TestClock();
        var draft = new ReportDraft("1.0", "Windows", clock)
        {
            Message = "Original report", Summary = "Sound issue", ReplyTo = "private@example.org",
            IncludeLogs = true, Diagnostics = "Reviewed diagnostic text"
        };
        Assert.False(draft.StartSeparateReport());
        Assert.Null(draft.Prepare(out var first));
        Assert.False(draft.StartSeparateReport());
        clock.Now += TimeSpan.FromMinutes(1);
        var retryAt = clock.Now.AddSeconds(30);
        draft.RecordResult(first, new(blocked, retryAt));
        Assert.Equal(blocked, draft.Prepare(out var previous)?.Status);
        Assert.Equal(first, previous);

        Assert.True(draft.CanStartSeparateReport);
        Assert.True(draft.StartSeparateReport());
        Assert.False(draft.CanStartSeparateReport);
        Assert.False(draft.StartSeparateReport());
        Assert.Equal(new ReportResult(ReportStatus.RateLimited, retryAt), draft.Prepare(out _));

        clock.Now = retryAt;
        Assert.Null(draft.Prepare(out var separate));
        Assert.NotEqual(first.ReportId, separate.ReportId);
        Assert.Equal(first.Details, separate.Details);
        Assert.Equal(retryAt, separate.FirstAttemptAt);
        Assert.Contains(separate.ReportId.ToString(), draft.CopyReportText());
        Assert.Null(draft.Prepare(out var retry));
        Assert.Equal(separate, retry);
    }

    [Fact]
    public void StartsASeparateReportAfterTheLocalRetryWindowExpires()
    {
        var clock = new TestClock();
        var draft = new ReportDraft("1.0", "Windows", clock) { Message = "Original report" };
        Assert.Null(draft.Prepare(out var first));
        clock.Now += TimeSpan.FromHours(23);
        Assert.Equal(ReportStatus.RetryWindowExpired, draft.Prepare(out _)?.Status);

        Assert.True(draft.StartSeparateReport());
        Assert.Null(draft.Prepare(out var separate));
        Assert.NotEqual(first.ReportId, separate.ReportId);
        Assert.Equal(first.Details, separate.Details);
        Assert.Equal(clock.Now, separate.FirstAttemptAt);
    }
}

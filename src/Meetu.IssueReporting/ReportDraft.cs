namespace Meetu.IssueReporting;

// Drafts and retry IDs live in memory only. Restoring previously submitted details restores their ID.
public sealed class ReportDraft(string appVersion, string os, TimeProvider? clock = null)
{
    private sealed class Attempt(Guid id)
    {
        public Guid Id { get; } = id;
        public DateTimeOffset? FirstAttemptAt { get; set; }
        public ReportStatus? BlockedStatus { get; set; }

        public ReportStatus? GetBlockedStatus(DateTimeOffset now) =>
            now >= FirstAttemptAt + IssueIntakeClient.RetryWindow ? ReportStatus.RetryWindowExpired : BlockedStatus;
    }

    private readonly Dictionary<ReportDetails, Attempt> attempts = [];
    private readonly TimeProvider clock = clock ?? TimeProvider.System;
    private Guid nextId = Guid.NewGuid();

    public string Summary { get; set; } = "";
    public string Message { get; set; } = "";
    public string ReplyTo { get; set; } = "";
    public bool IncludeLogs { get; set; }
    public string? Diagnostics { get; set; }
    public bool HasAttemptedSubmission { get; private set; }
    public DateTimeOffset? RetryAt { get; private set; }
    public bool CanStartSeparateReport => FindBlockedDetails() is not null;

    public ReportResult? Prepare(out ReportSubmission submission)
    {
        HasAttemptedSubmission = true;
        var details = CurrentDetails();
        var attempt = GetAttempt(details);
        var now = clock.GetUtcNow();
        submission = new ReportSubmission(attempt.Id, details, attempt.FirstAttemptAt ?? now);
        if (attempt.GetBlockedStatus(now) is { } blocked) return new(blocked);
        if (RetryAt > now) return new(ReportStatus.RateLimited, RetryAt);
        attempt.FirstAttemptAt ??= now;
        return null;
    }

    public void RecordResult(ReportSubmission submission, ReportResult result)
    {
        if (result.RetryAt is { } retry && (RetryAt is null || retry > RetryAt.Value)) RetryAt = retry;
        if (result.Status is ReportStatus.ReportIdConflict or ReportStatus.RetryWindowExpired &&
            attempts.TryGetValue(submission.Details, out var attempt) && attempt.Id == submission.ReportId)
            attempt.BlockedStatus = result.Status;
    }

    public bool StartSeparateReport()
    {
        if (FindBlockedDetails() is not { } details) return false;
        attempts[details] = new Attempt(Guid.NewGuid());
        return true;
    }

    public string CopyReportText()
    {
        Guid id;
        try { id = GetAttempt(CurrentDetails()).Id; }
        catch (ReportValidationException)
        {
            // Copy remains available for a draft that did not pass validation.
            id = nextId;
        }
        var summary = string.IsNullOrWhiteSpace(Summary) ? "" : $"Summary: {Summary}\n";
        return $"Project: {ReportDetails.Project}\nVersion: {appVersion}\nOS: {os}\nReport ID: {id:D}\n\n{summary}{Message}";
    }

    private ReportDetails CurrentDetails() =>
        ReportPayload.Validate(new(appVersion, os, Summary, Message, ReplyTo, IncludeLogs, Diagnostics));

    private ReportDetails? FindBlockedDetails()
    {
        if (!HasAttemptedSubmission) return null;
        try
        {
            var details = CurrentDetails();
            return attempts.TryGetValue(details, out var attempt) && attempt.GetBlockedStatus(clock.GetUtcNow()) is not null
                ? details : null;
        }
        catch (ReportValidationException)
        {
            return null; // Only a valid draft with an existing blocked attempt can be restarted.
        }
    }

    private Attempt GetAttempt(ReportDetails details)
    {
        if (attempts.TryGetValue(details, out var existing)) return existing;
        var attempt = new Attempt(nextId);
        nextId = Guid.NewGuid();
        attempts.Add(details, attempt);
        return attempt;
    }
}

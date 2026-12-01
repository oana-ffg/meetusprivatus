using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace Meetu.IssueReporting;

public enum ReportStatus
{
    Submitted, AlreadySubmitted, InvalidChallenge, InvalidReport, ReportPending, ReportIdConflict, BodyTooLarge,
    UnsupportedMediaType, RateLimited, DuplicateReport, DeliveryFailed, ServiceUnavailable, NetworkError,
    UnexpectedResponse, RetryWindowExpired
}

public sealed record ReportResult(ReportStatus Status, DateTimeOffset? RetryAt = null);

public sealed class IssueIntakeClient(HttpClient http, TimeProvider? clock = null)
{
    private static readonly Uri BaseUri = new("https://issue-intake.firefungames.workers.dev");
    private readonly TimeProvider clock = clock ?? TimeProvider.System;
    internal static readonly TimeSpan RetryWindow = TimeSpan.FromHours(23);

    private sealed record Challenge(string? Token, int? Difficulty, DateTimeOffset? ExpiresAt);
    private sealed record Reply(bool? Ok, Guid? ReportId, bool? Duplicate, string? Error, int? RetryAfterSeconds);

    public async Task<ReportResult> SubmitAsync(ReportSubmission submission, CancellationToken cancellationToken)
    {
        try
        {
            submission = submission with { Details = ReportPayload.Validate(submission.Details) };
            if (submission.ReportId.Version != 4 || (submission.ReportId.Variant & 0b1100) != 0b1000)
                return new(ReportStatus.InvalidReport);
        }
        catch (ReportValidationException)
        {
            return new(ReportStatus.InvalidReport);
        }

        try { ReportPayload.CheckMinimumBodySize(submission); }
        catch (ReportValidationException) { return new(ReportStatus.BodyTooLarge); }

        var retryDeadline = submission.FirstAttemptAt + RetryWindow;
        var refreshedChallenge = false;
        try
        {
            while (clock.GetUtcNow() < retryDeadline)
            {
                string token;
                int difficulty;
                TimeSpan budget;
                var requestedAt = clock.GetTimestamp();
                using (var response = await http.GetAsync(new Uri(BaseUri, "/v1/challenge"), cancellationToken).ConfigureAwait(false))
                {
                    if (response.StatusCode != HttpStatusCode.OK)
                        return await ReadResultAsync(response, submission.ReportId, cancellationToken).ConfigureAwait(false);
                    var challenge = await response.Content.ReadFromJsonAsync<Challenge>(cancellationToken).ConfigureAwait(false);
                    if (challenge is not { Token: { } issuedToken, Difficulty: >= 0 and <= 24, ExpiresAt: { } expires } ||
                        string.IsNullOrWhiteSpace(issuedToken) || expires.Offset != TimeSpan.Zero)
                        return new(ReportStatus.UnexpectedResponse);
                    token = issuedToken;
                    difficulty = challenge.Difficulty.Value;
                    // The v1 challenge lives for five minutes. Leave five seconds for posting.
                    budget = response.Headers.Date is { } date
                        ? TimeSpan.FromSeconds(Math.Clamp((expires - date).TotalSeconds, 0, 300) - 5)
                        : TimeSpan.FromMinutes(4.5);
                }

                // Include the challenge request time so network delays cannot extend the solve budget.
                var nonce = await SolveLiveChallengeAsync(token, difficulty, budget - clock.GetElapsedTime(requestedAt),
                    cancellationToken).ConfigureAwait(false);
                byte[]? body;
                try { body = nonce is null ? null : ReportPayload.Serialize(submission, token, nonce); }
                catch (ReportValidationException) { return new(ReportStatus.BodyTooLarge); }

                if (clock.GetUtcNow() >= retryDeadline) break;
                if (body is null || clock.GetElapsedTime(requestedAt) >= budget)
                {
                    if (refreshedChallenge) return new(ReportStatus.InvalidChallenge);
                    refreshedChallenge = true;
                    continue;
                }

                using var content = new ByteArrayContent(body);
                content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                using var posted = await http.PostAsync(new Uri(BaseUri, "/v1/reports"), content, cancellationToken).ConfigureAwait(false);
                var result = await ReadResultAsync(posted, submission.ReportId, cancellationToken).ConfigureAwait(false);
                if (result.Status != ReportStatus.InvalidChallenge || refreshedChallenge || result.RetryAt is not null)
                    return result;
                refreshedChallenge = true;
            }
            return new(ReportStatus.RetryWindowExpired);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new(ReportStatus.NetworkError);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException)
        {
            return new(ReportStatus.NetworkError);
        }
        catch (Exception exception) when (exception is JsonException or NotSupportedException)
        {
            return new(ReportStatus.UnexpectedResponse);
        }
    }

    private async Task<string?> SolveLiveChallengeAsync(string token, int difficulty, TimeSpan remaining,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (remaining <= TimeSpan.Zero) return null;
        using var expiry = new CancellationTokenSource(remaining, clock);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, expiry.Token);
        try { return await ProofOfWork.SolveAsync(token, difficulty, stop.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (expiry.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private async Task<ReportResult> ReadResultAsync(HttpResponseMessage response, Guid reportId, CancellationToken cancellationToken)
    {
        Reply? reply;
        try { reply = await response.Content.ReadFromJsonAsync<Reply>(cancellationToken).ConfigureAwait(false); }
        catch (Exception exception) when (exception is JsonException or NotSupportedException)
        {
            // Gateways can return HTML or empty bodies. The status and retry headers still apply.
            reply = null;
        }

        var now = clock.GetUtcNow();
        var header = response.Headers.RetryAfter;
        var retryAt = header?.Date ?? (header?.Delta is { } delay ? now + delay : null);
        if (retryAt is null && reply?.RetryAfterSeconds is > 0) retryAt = now.AddSeconds(reply.RetryAfterSeconds.Value);
        if (retryAt <= now) retryAt = null;

        var status = ((int)response.StatusCode, reply?.Error) switch
        {
            (201, _) when reply is { Ok: true, ReportId: { } id } && id == reportId => ReportStatus.Submitted,
            (200, _) when reply is { Ok: true, Duplicate: true, ReportId: { } id } && id == reportId => ReportStatus.AlreadySubmitted,
            (400, "invalid_challenge") => ReportStatus.InvalidChallenge,
            (400, _) => ReportStatus.InvalidReport,
            (409, "report_pending") => ReportStatus.ReportPending,
            (409, "report_id_conflict") => ReportStatus.ReportIdConflict,
            (413, _) => ReportStatus.BodyTooLarge,
            (415, _) => ReportStatus.UnsupportedMediaType,
            (429, "duplicate_report") => ReportStatus.DuplicateReport,
            (429, _) => ReportStatus.RateLimited,
            (502, _) => ReportStatus.DeliveryFailed,
            (503, _) => ReportStatus.ServiceUnavailable,
            _ => ReportStatus.UnexpectedResponse
        };
        if (status == ReportStatus.DeliveryFailed && retryAt is null) retryAt = now.AddSeconds(30);
        return new(status, retryAt);
    }
}

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Meetu.IssueReporting;
using Xunit;

namespace Meetu.IssueReporting.Tests;

internal sealed class TestClock : TimeProvider
{
    internal DateTimeOffset Now { get; set; } = new(2026, 12, 1, 21, 0, 0, TimeSpan.Zero);
    internal TimeSpan Elapsed { get; set; }
    internal Action<TimeSpan>? OnTimerCreated { get; set; }

    public override DateTimeOffset GetUtcNow() => Now;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => Elapsed.Ticks;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        OnTimerCreated?.Invoke(dueTime);
        return base.CreateTimer(callback, state, dueTime, period);
    }
}

public sealed class IssueIntakeClientTests
{
    private sealed record Request(HttpMethod Method, Uri Uri, string? ContentType, byte[]? Body);

    private sealed class TrackedChallengeContent(string json) : StringContent(json)
    {
        internal bool Disposed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            if (disposing) Disposed = true;
            base.Dispose(disposing);
        }
    }

    private sealed class ScriptedHandler(params Func<HttpResponseMessage>[] replies) : HttpMessageHandler
    {
        internal List<Request> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var call = Requests.Count;
            Requests.Add(new(request.Method, request.RequestUri!, request.Content?.Headers.ContentType?.ToString(),
                request.Content is null ? null : await request.Content.ReadAsByteArrayAsync(cancellationToken)));
            if (call >= replies.Length) throw new InvalidOperationException("The client made an unexpected request.");
            return replies[call]();
        }
    }

    private static ReportSubmission Submission(TestClock clock) => new(ReportPayloadTests.ReportId, ReportPayloadTests.Details, clock.Now);

    private static HttpResponseMessage Json(int status, object payload) => new((HttpStatusCode)status) { Content = JsonContent.Create(payload) };

    private static HttpResponseMessage Challenge(TestClock clock, string token = "issued", int difficulty = 0,
        DateTimeOffset? expiresAt = null, bool includeDate = true)
    {
        var response = Json(200, new { token, difficulty, expiresAt = expiresAt ?? clock.Now.AddMinutes(5) });
        if (includeDate) response.Headers.Date = clock.Now;
        return response;
    }

    private static HttpResponseMessage Accepted(int status, bool duplicate = false, Guid? reportId = null) =>
        Json(status, new { ok = true, reportId = reportId ?? ReportPayloadTests.ReportId, duplicate });

    [Theory]
    [InlineData(201, false, ReportStatus.Submitted)]
    [InlineData(200, true, ReportStatus.AlreadySubmitted)]
    [InlineData(200, false, ReportStatus.UnexpectedResponse)]
    public async Task GetsAChallengePostsJsonAndUnderstandsSuccessReceipts(int status, bool duplicate, ReportStatus expected)
    {
        var clock = new TestClock();
        var handler = new ScriptedHandler(() => Challenge(clock), () => Accepted(status, duplicate));
        using var http = new HttpClient(handler);
        var result = await new IssueIntakeClient(http, clock).SubmitAsync(Submission(clock), CancellationToken.None);

        Assert.Equal(expected, result.Status);
        Assert.Collection(handler.Requests, get =>
        {
            Assert.Equal(HttpMethod.Get, get.Method);
            Assert.Equal("https://issue-intake.firefungames.workers.dev/v1/challenge", get.Uri.AbsoluteUri);
            Assert.Null(get.Body);
        }, post =>
        {
            Assert.Equal(HttpMethod.Post, post.Method);
            Assert.Equal("https://issue-intake.firefungames.workers.dev/v1/reports", post.Uri.AbsoluteUri);
            Assert.Equal("application/json", post.ContentType);
            using var json = JsonDocument.Parse(post.Body!);
            Assert.Equal(ReportPayloadTests.ReportId, json.RootElement.GetProperty("reportId").GetGuid());
            Assert.Equal("issued", json.RootElement.GetProperty("challengeToken").GetString());
            Assert.Equal("0", json.RootElement.GetProperty("challengeNonce").GetString());
            Assert.False(json.RootElement.GetProperty("includeLogs").GetBoolean());
            Assert.False(json.RootElement.TryGetProperty("logs", out _));
        });
    }

    [Fact]
    public async Task RejectsASuccessReceiptForAnotherId()
    {
        var clock = new TestClock();
        var handler = new ScriptedHandler(() => Challenge(clock), () => Accepted(201, reportId: Guid.NewGuid()));
        using var http = new HttpClient(handler);
        var result = await new IssueIntakeClient(http, clock).SubmitAsync(Submission(clock), CancellationToken.None);
        Assert.Equal(ReportStatus.UnexpectedResponse, result.Status);
    }

    [Theory]
    [InlineData(360, true)]
    [InlineData(295, true)]
    [InlineData(360, false)]
    [InlineData(295, false)]
    public async Task SubmitsWithProofOfWorkWhenTheLocalClockRunsFast(int skewSeconds, bool includeDate)
    {
        var serverClock = new TestClock();
        var clientClock = new TestClock { Now = serverClock.Now.AddSeconds(skewSeconds) };
        clientClock.OnTimerCreated = _ =>
        {
            // Cross the server's absolute expiration on the local wall clock without exhausting the solve budget.
            clientClock.Elapsed += TimeSpan.FromSeconds(6);
            clientClock.Now += TimeSpan.FromSeconds(6);
        };
        var handler = new ScriptedHandler(
            () => Challenge(serverClock, "meetu-test", difficulty: 12, includeDate: includeDate), () => Accepted(201));
        using var http = new HttpClient(handler);

        var result = await new IssueIntakeClient(http, clientClock).SubmitAsync(Submission(clientClock), CancellationToken.None);

        Assert.Equal(ReportStatus.Submitted, result.Status);
        Assert.Equal(new[] { HttpMethod.Get, HttpMethod.Post }, handler.Requests.Select(request => request.Method));
        using var posted = JsonDocument.Parse(handler.Requests[1].Body!);
        Assert.Equal("3991", posted.RootElement.GetProperty("challengeNonce").GetString());
    }

    [Theory]
    [InlineData(true, 283)]
    [InlineData(false, 258)]
    public async Task CountsRequestTimeAndDisposesChallengeContentBeforeSolving(bool includeDate, int expectedSeconds)
    {
        var clock = new TestClock();
        using var content = new TrackedChallengeContent(JsonSerializer.Serialize(new
        {
            token = "meetu-test", difficulty = 12, expiresAt = clock.Now.AddMinutes(5)
        }));
        var handler = new ScriptedHandler(() =>
        {
            clock.Elapsed += TimeSpan.FromSeconds(12);
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            if (includeDate) response.Headers.Date = clock.Now;
            return response;
        }, () => Accepted(201));
        TimeSpan? solveBudget = null;
        clock.OnTimerCreated = budget =>
        {
            Assert.True(content.Disposed);
            solveBudget = budget;
        };
        using var http = new HttpClient(handler);

        var result = await new IssueIntakeClient(http, clock).SubmitAsync(Submission(clock), CancellationToken.None);

        Assert.Equal(ReportStatus.Submitted, result.Status);
        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), solveBudget);
    }

    [Theory]
    [InlineData(30, true, 25)]
    [InlineData(600, true, 295)]
    [InlineData(30, false, 270)]
    public async Task ALocallyExpiredSolveUsesTheOneRefreshAndDoesNotPostItsNonce(int lifetimeSeconds, bool includeDate, int budgetSeconds)
    {
        var clock = new TestClock();
        var handler = new ScriptedHandler(
            () => Challenge(clock, "meetu-test", difficulty: 12, expiresAt: clock.Now.AddSeconds(lifetimeSeconds), includeDate: includeDate),
            () => Challenge(clock, "fresh"),
            () => Json(400, new { error = "invalid_challenge" }));
        var budgets = new List<TimeSpan>();
        clock.OnTimerCreated = budget =>
        {
            budgets.Add(budget);
            if (budgets.Count == 1) clock.Elapsed += budget;
        };
        using var http = new HttpClient(handler);

        var result = await new IssueIntakeClient(http, clock).SubmitAsync(Submission(clock), CancellationToken.None);

        Assert.Equal(ReportStatus.InvalidChallenge, result.Status);
        Assert.Equal(new[] { TimeSpan.FromSeconds(budgetSeconds), TimeSpan.FromSeconds(295) }, budgets);
        Assert.Equal(new[] { HttpMethod.Get, HttpMethod.Get, HttpMethod.Post }, handler.Requests.Select(request => request.Method));
        using var posted = JsonDocument.Parse(handler.Requests[2].Body!);
        Assert.Equal("fresh", posted.RootElement.GetProperty("challengeToken").GetString());
    }

    [Theory]
    [InlineData(false, ReportStatus.Submitted)]
    [InlineData(true, ReportStatus.InvalidChallenge)]
    public async Task RefreshesAnInvalidChallengeOnlyOnceWithTheSameReportId(bool failsAgain, ReportStatus expected)
    {
        var clock = new TestClock();
        var handler = new ScriptedHandler(
            () => Challenge(clock, "first"),
            () => Json(400, new { error = "invalid_challenge" }),
            () => Challenge(clock, "meetu-test", difficulty: 12),
            () => failsAgain ? Json(400, new { error = "invalid_challenge" }) : Accepted(201));
        using var http = new HttpClient(handler);
        var submission = Submission(clock);
        var result = await new IssueIntakeClient(http, clock).SubmitAsync(submission, CancellationToken.None);

        Assert.Equal(expected, result.Status);
        Assert.Equal(new[] { HttpMethod.Get, HttpMethod.Post, HttpMethod.Get, HttpMethod.Post },
            handler.Requests.Select(request => request.Method));
        using var first = JsonDocument.Parse(handler.Requests[1].Body!);
        using var retry = JsonDocument.Parse(handler.Requests[3].Body!);
        Assert.Equal(submission.ReportId, first.RootElement.GetProperty("reportId").GetGuid());
        Assert.Equal(submission.ReportId, retry.RootElement.GetProperty("reportId").GetGuid());
        Assert.Equal("first", first.RootElement.GetProperty("challengeToken").GetString());
        Assert.Equal("meetu-test", retry.RootElement.GetProperty("challengeToken").GetString());
        Assert.Equal("3991", retry.RootElement.GetProperty("challengeNonce").GetString());
    }

    [Fact]
    public async Task ReplacesAnExpiredChallengeBeforePosting()
    {
        var clock = new TestClock();
        var handler = new ScriptedHandler(() => Challenge(clock, "expired", expiresAt: clock.Now),
            () => Challenge(clock, "fresh"), () => Accepted(201));
        using var http = new HttpClient(handler);
        var result = await new IssueIntakeClient(http, clock).SubmitAsync(Submission(clock), CancellationToken.None);

        Assert.Equal(ReportStatus.Submitted, result.Status);
        Assert.Equal(new[] { HttpMethod.Get, HttpMethod.Get, HttpMethod.Post }, handler.Requests.Select(request => request.Method));
        using var posted = JsonDocument.Parse(handler.Requests[2].Body!);
        Assert.Equal("fresh", posted.RootElement.GetProperty("challengeToken").GetString());
    }

    [Fact]
    public async Task ASecondExpiredChallengeStopsWithoutPosting()
    {
        var clock = new TestClock();
        var handler = new ScriptedHandler(() => Challenge(clock, expiresAt: clock.Now),
            () => Challenge(clock, expiresAt: clock.Now.AddSeconds(-1)));
        using var http = new HttpClient(handler);
        var result = await new IssueIntakeClient(http, clock).SubmitAsync(Submission(clock), CancellationToken.None);
        Assert.Equal(ReportStatus.InvalidChallenge, result.Status);
        Assert.All(handler.Requests, request => Assert.Equal(HttpMethod.Get, request.Method));
        Assert.Equal(2, handler.Requests.Count);
    }

    [Theory]
    [InlineData(400, "invalid_report", ReportStatus.InvalidReport)]
    [InlineData(400, "invalid_json", ReportStatus.InvalidReport)]
    [InlineData(409, "report_pending", ReportStatus.ReportPending)]
    [InlineData(409, "report_id_conflict", ReportStatus.ReportIdConflict)]
    [InlineData(413, "body_too_large", ReportStatus.BodyTooLarge)]
    [InlineData(415, "unsupported_media_type", ReportStatus.UnsupportedMediaType)]
    [InlineData(429, "rate_limited", ReportStatus.RateLimited)]
    [InlineData(429, "duplicate_report", ReportStatus.DuplicateReport)]
    [InlineData(502, "delivery_failed", ReportStatus.DeliveryFailed)]
    [InlineData(503, "service_unavailable", ReportStatus.ServiceUnavailable)]
    public async Task HandlesIntakeErrorsWithoutAutomaticallyResending(int status, string error, ReportStatus expected)
    {
        var clock = new TestClock();
        var handler = new ScriptedHandler(() => Challenge(clock), () => Json(status, new { ok = false, error }));
        using var http = new HttpClient(handler);
        var result = await new IssueIntakeClient(http, clock).SubmitAsync(Submission(clock), CancellationToken.None);
        Assert.Equal(expected, result.Status);
        Assert.Equal(2, handler.Requests.Count);
        if (status == 502) Assert.Equal(clock.Now.AddSeconds(30), result.RetryAt);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HonorsBothRetryAfterHeaderFormatsEvenWithAnHtmlBody(bool useDate)
    {
        var clock = new TestClock();
        var handler = new ScriptedHandler(() =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("<html>busy</html>") };
            response.Headers.RetryAfter = useDate
                ? new RetryConditionHeaderValue(clock.Now.AddSeconds(75))
                : new RetryConditionHeaderValue(TimeSpan.FromSeconds(75));
            return response;
        });
        using var http = new HttpClient(handler);
        var result = await new IssueIntakeClient(http, clock).SubmitAsync(Submission(clock), CancellationToken.None);
        Assert.Equal(new ReportResult(ReportStatus.RateLimited, clock.Now.AddSeconds(75)), result);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task UsesJsonRetryDelayWhenTheHeaderIsAbsent()
    {
        var clock = new TestClock();
        var handler = new ScriptedHandler(() => Challenge(clock),
            () => Json(409, new { error = "report_pending", retryAfterSeconds = 12 }));
        using var http = new HttpClient(handler);
        var result = await new IssueIntakeClient(http, clock).SubmitAsync(Submission(clock), CancellationToken.None);
        Assert.Equal(new ReportResult(ReportStatus.ReportPending, clock.Now.AddSeconds(12)), result);
    }

    [Fact]
    public async Task AFailedPostCanBeRetriedWithTheSameIdAndADifferentChallenge()
    {
        var clock = new TestClock();
        var handler = new ScriptedHandler(() => Challenge(clock, "first"),
            () => throw new HttpRequestException("Connection ended after POST"), () => Challenge(clock, "next"), () => Accepted(200, duplicate: true));
        using var http = new HttpClient(handler);
        var client = new IssueIntakeClient(http, clock);
        var submission = Submission(clock);
        var first = await client.SubmitAsync(submission, CancellationToken.None);
        var retry = await client.SubmitAsync(submission, CancellationToken.None);
        Assert.Equal(ReportStatus.NetworkError, first.Status);
        Assert.Equal(ReportStatus.AlreadySubmitted, retry.Status);
        using var firstPost = JsonDocument.Parse(handler.Requests[1].Body!);
        using var secondPost = JsonDocument.Parse(handler.Requests[3].Body!);
        Assert.Equal(firstPost.RootElement.GetProperty("reportId").GetGuid(), secondPost.RootElement.GetProperty("reportId").GetGuid());
        Assert.Equal("next", secondPost.RootElement.GetProperty("challengeToken").GetString());
    }

    [Fact]
    public async Task ChecksTheRetryDeadlineBeforeFetchingOrPosting()
    {
        var clock = new TestClock();
        var handler = new ScriptedHandler(() =>
        {
            clock.Now = clock.Now.AddSeconds(2);
            return Challenge(clock);
        });
        using var http = new HttpClient(handler);
        var client = new IssueIntakeClient(http, clock);
        var submission = Submission(clock) with { FirstAttemptAt = clock.Now.AddHours(-23).AddSeconds(1) };
        var first = await client.SubmitAsync(submission, CancellationToken.None);
        var retry = await client.SubmitAsync(submission, CancellationToken.None);
        Assert.Equal(ReportStatus.RetryWindowExpired, first.Status);
        Assert.Equal(ReportStatus.RetryWindowExpired, retry.Status);
        Assert.Equal(HttpMethod.Get, Assert.Single(handler.Requests).Method);
    }

    [Fact]
    public async Task ChecksFieldsAndMinimumBodySizeBeforeFetchingAChallenge()
    {
        var clock = new TestClock();
        var handler = new ScriptedHandler();
        using var http = new HttpClient(handler);
        var client = new IssueIntakeClient(http, clock);
        var submission = Submission(clock);
        var badMessage = await client.SubmitAsync(submission with { Details = submission.Details with { Message = " " } }, CancellationToken.None);
        var notV4 = await client.SubmitAsync(submission with { ReportId = Guid.CreateVersion7() }, CancellationToken.None);
        var bigBody = await client.SubmitAsync(submission with
        {
            Details = submission.Details with { Message = new string('\u0001', 4_000), IncludeLogs = true, Logs = new string('a', 50_000) }
        }, CancellationToken.None);
        Assert.Equal(ReportStatus.InvalidReport, badMessage.Status);
        Assert.Equal(ReportStatus.InvalidReport, notV4.Status);
        Assert.Equal(ReportStatus.BodyTooLarge, bigBody.Status);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task IncludesTheActualChallengeInTheByteLimitBeforePosting()
    {
        var clock = new TestClock();
        var handler = new ScriptedHandler(() => Challenge(clock, new string('x', 1_000)));
        using var http = new HttpClient(handler);
        var submission = Submission(clock);
        var result = await new IssueIntakeClient(http, clock).SubmitAsync(submission with
        {
            Details = submission.Details with { Message = new string('\u0001', 2_500), IncludeLogs = true, Logs = new string('a', 50_000) }
        }, CancellationToken.None);
        Assert.Equal(ReportStatus.BodyTooLarge, result.Status);
        Assert.Equal(HttpMethod.Get, Assert.Single(handler.Requests).Method);
    }
}

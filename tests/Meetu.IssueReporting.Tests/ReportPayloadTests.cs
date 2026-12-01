using System.Text;
using System.Text.Json;
using Meetu.IssueReporting;
using Xunit;

namespace Meetu.IssueReporting.Tests;

public sealed class ReportPayloadTests
{
    internal static readonly Guid ReportId = Guid.Parse("ece88fa7-d17d-45a6-8a77-1df8f9373b9e");
    internal static ReportDetails Details => new("0.2.0-preview.2", "Windows 11 x64", null, "Recording stopped early", null, false, null);

    [Fact]
    public void SerializesOnlyTheProtocolFieldsAndOmitsDisabledLogs()
    {
        var details = ReportPayload.Validate(Details with { Logs = "Do not send me" });
        var body = ReportPayload.Serialize(new ReportSubmission(ReportId, details, DateTimeOffset.UtcNow), "signed-token", "42");
        using var json = JsonDocument.Parse(body);
        var root = json.RootElement;
        Assert.Equal(new[] { "appVersion", "challengeNonce", "challengeToken", "includeLogs", "message", "os", "project", "reportId" },
            root.EnumerateObject().Select(field => field.Name).Order(StringComparer.Ordinal));
        Assert.Equal(ReportId, root.GetProperty("reportId").GetGuid());
        Assert.Equal("signed-token", root.GetProperty("challengeToken").GetString());
        Assert.Equal("42", root.GetProperty("challengeNonce").GetString());
        Assert.Equal("meetusprivatus", root.GetProperty("project").GetString());
        Assert.Equal(Details.AppVersion, root.GetProperty("appVersion").GetString());
        Assert.Equal(Details.Os, root.GetProperty("os").GetString());
        Assert.Equal(Details.Message, root.GetProperty("message").GetString());
        Assert.False(root.GetProperty("includeLogs").GetBoolean());
    }

    [Fact]
    public void TrimsSingleLineFieldsAndPreservesReviewedDiagnosticsAndMessageNewlines()
    {
        var details = ReportPayload.Validate(Details with
        {
            Summary = " Summary ", Message = "\tFirst line\r\nNext line 日本語\uFEFF",
            ReplyTo = " reporter+app@example.org ", IncludeLogs = true, Logs = "Version: 0.2\nOS: Windows "
        });
        using var json = JsonDocument.Parse(ReportPayload.Serialize(new(ReportId, details, DateTimeOffset.UtcNow), "token", "0"));
        var root = json.RootElement;
        Assert.True(root.GetProperty("includeLogs").GetBoolean());
        Assert.Equal("Summary", root.GetProperty("summary").GetString());
        Assert.Equal("First line\r\nNext line 日本語", root.GetProperty("message").GetString());
        Assert.Equal("reporter+app@example.org", root.GetProperty("replyTo").GetString());
        Assert.Equal("Version: 0.2\nOS: Windows ", root.GetProperty("logs").GetString());
    }

    [Fact]
    public void EnforcesLogBytesAndCountsEscapingAndChallengeInWholeBodyLimit()
    {
        var logs = new string('é', 25_000);
        Assert.Equal(50_000, Encoding.UTF8.GetByteCount(logs));
        var details = ReportPayload.Validate(Details with { IncludeLogs = true, Logs = logs, Message = new string('\u0001', 2_500) });
        Assert.Throws<ReportValidationException>(() => ReportPayload.Validate(details with { Logs = logs + "x" }));

        var submission = new ReportSubmission(ReportId, details, DateTimeOffset.UtcNow);
        var remaining = 65_536 - ReportPayload.Serialize(submission, "", "0").Length;
        var token = new string('t', remaining);
        Assert.Equal(65_536, ReportPayload.Serialize(submission, token, "0").Length);
        Assert.Throws<ReportValidationException>(() => ReportPayload.Serialize(submission, token + "a", "0"));
    }

    [Fact]
    public void DescriptionLimitCountsUtf16UnitsAndRejectsBrokenUnicode()
    {
        var emoji = string.Concat(Enumerable.Repeat("💡", 2_000));
        Assert.Equal(emoji, ReportPayload.Validate(Details with { Message = emoji }).Message);
        Assert.Throws<ReportValidationException>(() => ReportPayload.Validate(Details with { Message = emoji + "x" }));
        Assert.Throws<ReportValidationException>(() => ReportPayload.Validate(Details with { Message = "\uD800" }));
    }

    [Theory]
    [InlineData("Name <user@example.org>")]
    [InlineData("one@example.org,two@example.org")]
    [InlineData("user@example.org\n")]
    [InlineData("møøse@example.org")]
    [InlineData("double..dot@example.org")]
    [InlineData("user@localhost")]
    public void RejectsInvalidReplyAddresses(string address) =>
        Assert.Throws<ReportValidationException>(() => ReportPayload.Validate(Details with { ReplyTo = address }));

    [Fact]
    public void RejectsInvalidOrOversizedSingleLineFieldsAndBlankDescription()
    {
        Assert.Throws<ReportValidationException>(() => ReportPayload.Validate(Details with { AppVersion = "V0.2" }));
        Assert.Throws<ReportValidationException>(() => ReportPayload.Validate(Details with { AppVersion = new string('1', 65) }));
        Assert.Throws<ReportValidationException>(() => ReportPayload.Validate(Details with { Os = new string('o', 121) }));
        Assert.Throws<ReportValidationException>(() => ReportPayload.Validate(Details with { Summary = new string('s', 161) }));
        Assert.Throws<ReportValidationException>(() => ReportPayload.Validate(Details with { Summary = "multi\nline" }));
        Assert.Throws<ReportValidationException>(() => ReportPayload.Validate(Details with { Message = " \t\r\n\uFEFF" }));
    }
}

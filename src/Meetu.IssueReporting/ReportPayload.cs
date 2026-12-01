using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Meetu.IssueReporting;

public sealed record ReportDetails(string AppVersion, string? Os, string? Summary, string Message, string? ReplyTo,
    bool IncludeLogs, string? Logs)
{
    public const string Project = "meetusprivatus";
}

public sealed record ReportSubmission(Guid ReportId, ReportDetails Details, DateTimeOffset FirstAttemptAt);

public sealed class ReportValidationException(string message) : Exception(message);

public static partial class ReportPayload
{
    private const int MaxBodyBytes = 65_536;
    private const int MaxLogBytes = 50_000;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    // The intake Worker accepts a plain ASCII address with a dotted domain and no display name.
    [GeneratedRegex(@"\A[a-z0-9!#$%&'*+/=?^_`{|}~-]+(?:\.[a-z0-9!#$%&'*+/=?^_`{|}~-]+)*@(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex PlainEmail();

    public static ReportDetails Validate(ReportDetails details)
    {
        var version = Line(details.AppVersion, 64, "App version");
        if (version is null || version[0] is 'v' or 'V')
            throw new ReportValidationException("The app version is invalid.");
        var os = Line(details.Os, 120, "Operating system");
        var summary = Line(details.Summary, 160, "Summary");
        var message = Trim(details.Message);
        if (message.Length is < 1 or > 4000)
            throw new ReportValidationException("Enter a description between 1 and 4,000 characters.");
        var replyTo = Line(details.ReplyTo, 254, "Reply email");
        if (replyTo is not null && (replyTo.Any(character => !char.IsAscii(character)) ||
            !PlainEmail().IsMatch(replyTo) || replyTo.IndexOf('@') > 64))
            throw new ReportValidationException("Enter one reply email address, or leave it blank.");

        var logs = details.IncludeLogs ? details.Logs : null;
        try
        {
            _ = StrictUtf8.GetByteCount(message);
            if (logs is not null && StrictUtf8.GetByteCount(logs) > MaxLogBytes)
                throw new ReportValidationException("The diagnostics exceed 50,000 UTF-8 bytes. Turn off diagnostics to send the report.");
        }
        catch (EncoderFallbackException)
        {
            throw new ReportValidationException("The report contains invalid Unicode text.");
        }

        return new ReportDetails(version, os, summary, message, replyTo, details.IncludeLogs, logs);
    }

    private static string? Line(string? value, int limit, string label)
    {
        if (value is null) return null;
        if (value.Contains('\r') || value.Contains('\n'))
            throw new ReportValidationException($"{label} must be on one line.");
        var trimmed = Trim(value);
        if (trimmed.Length > limit)
            throw new ReportValidationException($"{label} must be at most {limit} characters.");
        try { _ = StrictUtf8.GetByteCount(trimmed); }
        catch (EncoderFallbackException) { throw new ReportValidationException($"{label} contains invalid Unicode text."); }
        return trimmed.Length == 0 ? null : trimmed;
    }

    // Match JavaScript String.trim() at the intake boundary.
    private static string Trim(string value)
    {
        static bool IsSpace(char c) => c is '\u0009' or '\u000A' or '\u000B' or '\u000C' or '\u000D' or '\u0020'
            or '\u00A0' or '\u1680' or >= '\u2000' and <= '\u200A' or '\u2028' or '\u2029' or '\u202F' or '\u205F' or '\u3000' or '\uFEFF';
        var start = 0;
        var end = value.Length;
        while (start < end && IsSpace(value[start])) start++;
        while (end > start && IsSpace(value[end - 1])) end--;
        return value[start..end];
    }

    internal static void CheckMinimumBodySize(ReportSubmission submission) =>
        _ = Serialize(submission, "", "");

    internal static byte[] Serialize(ReportSubmission submission, string token, string nonce)
    {
        var details = submission.Details;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            submission.ReportId,
            ChallengeToken = token,
            ChallengeNonce = nonce,
            ReportDetails.Project,
            details.AppVersion,
            details.Os,
            details.Summary,
            details.Message,
            details.ReplyTo,
            details.IncludeLogs,
            details.Logs
        }, JsonOptions);
        if (bytes.Length > MaxBodyBytes)
            throw new ReportValidationException("The report exceeds 65,536 UTF-8 bytes. Shorten it or turn off diagnostics.");
        return bytes;
    }
}

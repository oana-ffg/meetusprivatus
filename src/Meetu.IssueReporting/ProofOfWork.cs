using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace Meetu.IssueReporting;

public static class ProofOfWork
{
    public static Task<string> SolveAsync(string token, int difficulty, CancellationToken cancellationToken) =>
        Task.Run(() => Solve(token, difficulty, cancellationToken), cancellationToken);

    private static string Solve(string token, int difficulty, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(difficulty);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(difficulty, 24);
        cancellationToken.ThrowIfCancellationRequested();
        if (difficulty == 0) return "0";

        var prefixLength = Encoding.UTF8.GetByteCount(token) + 1;
        Span<byte> input = new byte[prefixLength + 20]; // An unsigned 64-bit decimal nonce fits in 20 bytes.
        Encoding.UTF8.GetBytes(token, input);
        input[prefixLength - 1] = (byte)':';
        Span<byte> hash = stackalloc byte[32];

        for (ulong nonce = 0; ; nonce++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Utf8Formatter.TryFormat(nonce, input[prefixLength..], out var nonceLength);
            SHA256.HashData(input[..(prefixLength + nonceLength)], hash);
            if (HasLeadingZeroBits(hash, difficulty))
                return Encoding.ASCII.GetString(input.Slice(prefixLength, nonceLength));
        }
    }

    internal static bool HasLeadingZeroBits(ReadOnlySpan<byte> hash, int difficulty)
    {
        var fullBytes = difficulty / 8;
        var remainingBits = difficulty % 8;
        return !hash[..fullBytes].ContainsAnyExcept((byte)0) &&
            (remainingBits == 0 || (hash[fullBytes] >> (8 - remainingBits)) == 0);
    }
}

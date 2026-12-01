using System.Security.Cryptography;
using System.Text;
using Meetu.IssueReporting;
using Xunit;

namespace Meetu.IssueReporting.Tests;

public sealed class ProofOfWorkTests
{
    [Theory]
    [InlineData(0, "0")]
    [InlineData(8, "9")]
    [InlineData(12, "3991")]
    public async Task FindsFirstDecimalNonce(int difficulty, string expectedNonce)
    {
        const string token = "meetu-test";
        var nonce = await ProofOfWork.SolveAsync(token, difficulty, CancellationToken.None);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{token}:{nonce}"));
        Assert.Equal(expectedNonce, nonce);
        Assert.True(((hash[0] << 8) | hash[1]) >> (16 - difficulty) == 0);
    }

    [Fact]
    public void TestsHighBitsAtTheByteBoundary()
    {
        Assert.True(ProofOfWork.HasLeadingZeroBits([0xff, 0xff], 0));
        Assert.False(ProofOfWork.HasLeadingZeroBits([0x01, 0x00], 8));
        Assert.True(ProofOfWork.HasLeadingZeroBits([0x00, 0xff], 8));
        Assert.True(ProofOfWork.HasLeadingZeroBits([0x00, 0x0f], 12));
        Assert.False(ProofOfWork.HasLeadingZeroBits([0x00, 0x10], 12));
    }

    [Fact]
    public async Task CanCancelEvenAtTheLowestDifficulty()
    {
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ProofOfWork.SolveAsync("meetu-test", 0, new CancellationToken(canceled: true)));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(25)]
    public async Task RejectsDifficultiesOutsideProtocol(int difficulty)
    {
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => ProofOfWork.SolveAsync("token", difficulty, CancellationToken.None));
    }
}

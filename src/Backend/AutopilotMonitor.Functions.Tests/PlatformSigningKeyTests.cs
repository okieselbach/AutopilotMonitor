using AutopilotMonitor.Shared.Security;
using Xunit;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// The platform HMAC key behind continuation tokens, download and invitation tickets and the push
/// Topic: base64 that decodes to at least 32 bytes. The bounds are literals on purpose, so lowering
/// the floor in the loader fails here.
/// </summary>
public class PlatformSigningKeyTests
{
    private static string KeyOfLength(int bytes)
    {
        var key = new byte[bytes];
        for (int i = 0; i < key.Length; i++) key[i] = (byte)(i * 5 + 3);
        return Convert.ToBase64String(key);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Parse_MissingKey_NamesTheSettingAndTheConsumer(string? raw)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => PlatformSigningKey.Parse(raw, "ContinuationToken"));

        Assert.Contains("PaginationTokenSigningKey", ex.Message);
        Assert.Contains("ContinuationToken", ex.Message);
    }

    [Fact]
    public void Parse_TextThatIsNotBase64_Throws()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => PlatformSigningKey.Parse("not base64!", "ContinuationToken"));

        Assert.IsType<FormatException>(ex.InnerException);
    }

    [Fact]
    public void Parse_KeyOneByteShortOfTheFloor_ThrowsWithItsLength()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => PlatformSigningKey.Parse(KeyOfLength(31), "DiagnosticsDownloadTicket"));

        Assert.Contains("31 bytes", ex.Message);
        Assert.Contains("DiagnosticsDownloadTicket", ex.Message);
    }

    [Theory]
    [InlineData(32)]
    [InlineData(64)]
    public void Parse_KeyAtOrAboveTheFloor_ReturnsTheDecodedBytes(int length)
    {
        var raw = KeyOfLength(length);

        Assert.Equal(Convert.FromBase64String(raw), PlatformSigningKey.Parse(raw, "DelegationInviteTicket"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not base64!")]
    public void TryParse_MissingOrMalformedKey_ReturnsNullWithTheReason(string? raw)
    {
        Assert.Null(PlatformSigningKey.TryParse(raw, "push Topic", out var problem));
        Assert.Contains("PaginationTokenSigningKey", problem);
    }

    [Fact]
    public void TryParse_ShortKey_ReturnsNullAndNeverEchoesTheKey()
    {
        var raw = KeyOfLength(16);

        Assert.Null(PlatformSigningKey.TryParse(raw, "push Topic", out var problem));
        Assert.Contains("16 bytes", problem);
        Assert.DoesNotContain(raw, problem);
    }

    [Fact]
    public void TryParse_ValidKey_ReturnsTheDecodedBytesAndNoProblem()
    {
        var raw = KeyOfLength(32);

        Assert.Equal(Convert.FromBase64String(raw), PlatformSigningKey.TryParse(raw, "push Topic", out var problem));
        Assert.Null(problem);
    }
}

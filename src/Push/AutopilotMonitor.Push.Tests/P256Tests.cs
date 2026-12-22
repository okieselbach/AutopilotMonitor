using System.Numerics;
using AutopilotMonitor.Push;

namespace AutopilotMonitor.Push.Tests;

public class P256Tests
{
    // NIST SP 800-186 (February 2023), section 3.2.1.3. Copied from the standard, never from P256:
    // values taken from the class under test would prove nothing.
    private const string StandardP = "ffffffff 00000001 00000000 00000000 00000000 ffffffff ffffffff ffffffff";
    private const string StandardB = "5ac635d8 aa3a93e7 b3ebbd55 769886bc 651d06b0 cc53b0f6 3bce3c3e 27d2604b";
    private const string StandardGx = "6b17d1f2 e12c4247 f8bce6e5 63a440f2 77037d81 2deb33a0 f4a13945 d898c296";
    private const string StandardGy = "4fe342e2 fe1a7f9b 8ee7eb4a 7c0f9e16 2bce3357 6b315ece cbb64068 37bf51f5";

    [Fact]
    public void Constants_match_the_published_curve_parameters()
    {
        Assert.Equal(new BigInteger(Standard(StandardP), isUnsigned: true, isBigEndian: true), P256.Prime);
        Assert.Equal(new BigInteger(Standard(StandardB), isUnsigned: true, isBigEndian: true), P256.B);
    }

    [Fact]
    public void The_published_base_point_is_on_the_curve()
    {
        // Covers a = -3, which P256 holds only inside the equation.
        Assert.True(P256.IsOnCurve(Standard(StandardGx), Standard(StandardGy)));
    }

    [Fact]
    public void Generated_points_are_on_the_curve_and_a_flipped_bit_is_not()
    {
        for (var i = 0; i < 8; i++)
        {
            var (point, key) = TestKeys.UserAgentKey();
            key.Dispose();
            Assert.True(P256.IsOnCurve(point.AsSpan(1, 32), point.AsSpan(33, 32)));

            point[1 + (i * 7) % 64] ^= 0x01;
            Assert.False(P256.IsOnCurve(point.AsSpan(1, 32), point.AsSpan(33, 32)));
        }
    }

    [Fact]
    public void Coordinates_outside_the_field_and_wrong_lengths_are_rejected()
    {
        var p = P256.Prime.ToByteArray(isUnsigned: true, isBigEndian: true);
        Assert.False(P256.IsOnCurve(p, new byte[32]));
        Assert.False(P256.IsOnCurve(new byte[32], p));
        Assert.False(P256.IsOnCurve(new byte[31], new byte[32]));
        Assert.False(P256.IsOnCurve(new byte[32], new byte[33]));
        Assert.False(P256.IsOnCurve(new byte[32], new byte[32]));
    }

    private static byte[] Standard(string hex) => Convert.FromHexString(hex.Replace(" ", ""));
}

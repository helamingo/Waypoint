using Waypoint.Web;

namespace Waypoint.Web.Tests;

public sealed class TotpTests
{
    [Theory]
    [InlineData(59, "94287082")]
    [InlineData(1111111109, "07081804")]
    [InlineData(1234567890, "89005924")]
    public void Rfc6238_sha1_vectors_match(long unixSeconds, string expected)
    {
        string secret = Totp.Base32Encode(System.Text.Encoding.ASCII.GetBytes("12345678901234567890"));
        Assert.Equal(expected, Totp.Code(secret, DateTimeOffset.FromUnixTimeSeconds(unixSeconds), digits: 8));
    }

    [Fact]
    public void Base32_round_trips_and_rejects_bad_characters()
    {
        byte[] data = [0, 1, 2, 250, 251, 252, 253, 254, 255];
        string encoded = Totp.Base32Encode(data);
        Assert.Equal(data, Totp.Base32Decode(encoded));
        Assert.Equal(data, Totp.Base32Decode(encoded.ToLowerInvariant()));
        Assert.Throws<FormatException>(() => Totp.Base32Decode("ABC!"));
    }

    [Fact]
    public void Generated_secret_and_codes_follow_the_authenticator_format()
    {
        string secret = Totp.GenerateSecret();
        Assert.True(Totp.IsValidSecret(secret));
        Assert.False(Totp.IsValidSecret("not-base32!"));
        var codes = Totp.GenerateRecoveryCodes(3);
        Assert.Equal(3, codes.Count);
        Assert.All(codes, code => Assert.Matches("^[A-Z2-9]{5}-[A-Z2-9]{5}$", code));
        Assert.Equal(10, Totp.NormalizeRecoveryCode(codes[0]).Length);
    }

    [Fact]
    public void Verify_accepts_clock_skew_and_requires_digits()
    {
        string secret = Totp.GenerateSecret();
        var now = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000);
        string current = Totp.Code(secret, now);
        Assert.True(Totp.TryVerify(secret, current, now, out long step, window: 1));
        Assert.Equal(now.ToUnixTimeSeconds() / 30, step);
        string next = Totp.Code(secret, now.AddSeconds(30));
        Assert.True(Totp.TryVerify(secret, next, now, out long nextStep, window: 1));
        Assert.Equal(step + 1, nextStep);
        Assert.False(Totp.TryVerify(secret, "12345", now, out _));
        Assert.False(Totp.TryVerify(secret, "abcdef", now, out _));
        Assert.False(Totp.TryVerify(secret, new string('0', 6), now, out _, window: 0));
    }
}

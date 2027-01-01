using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Waypoint.Web;

/// <summary>RFC 6238 TOTP (SHA-1, 6 digits, 30 s) and RFC 4648 Base32 for authenticator apps.</summary>
public static class Totp
{
    const string Base32Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
    const string RecoveryAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
    public const int Digits = 6;
    public const int PeriodSeconds = 30;

    public static string GenerateSecret(int bytes = 20)
    {
        Span<byte> data = stackalloc byte[bytes];
        RandomNumberGenerator.Fill(data);
        return Base32Encode(data);
    }

    public static bool IsValidSecret(string? secret)
    {
        if (string.IsNullOrWhiteSpace(secret)) return false;
        try { return Base32Decode(secret).Length >= 10; }
        catch (FormatException) { return false; }
    }

    public static string Code(string secret, DateTimeOffset at, int digits = Digits, int period = PeriodSeconds)
    {
        byte[] key = Base32Decode(secret);
        long counter = at.ToUnixTimeSeconds() / period;
        Span<byte> counterBytes = stackalloc byte[8];
        System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(counterBytes, counter);
        using var hmac = new HMACSHA1(key);
        byte[] hash = hmac.ComputeHash(counterBytes.ToArray());
        int offset = hash[^1] & 0x0f;
        int binary = ((hash[offset] & 0x7f) << 24)
            | ((hash[offset + 1] & 0xff) << 16)
            | ((hash[offset + 2] & 0xff) << 8)
            | (hash[offset + 3] & 0xff);
        int modulus = 1;
        for (int i = 0; i < digits; i++) modulus *= 10;
        return (binary % modulus).ToString(new string('0', digits), CultureInfo.InvariantCulture);
    }

    /// <summary>Checks a 6-digit code against the current 30-second step and ±1 step for clock skew.</summary>
    public static bool TryVerify(string secret, string? code, DateTimeOffset now, out long matchedStep, int window = 1, int period = PeriodSeconds)
    {
        matchedStep = -1;
        if (string.IsNullOrWhiteSpace(secret) || string.IsNullOrWhiteSpace(code)) return false;
        var digits = new StringBuilder();
        foreach (char c in code)
            if (char.IsDigit(c)) digits.Append(c);
        if (digits.Length != Digits) return false;
        string candidate = digits.ToString();
        long current = now.ToUnixTimeSeconds() / period;
        for (int offset = -window; offset <= window; offset++)
        {
            long step = current + offset;
            string expected = Code(secret, DateTimeOffset.FromUnixTimeSeconds(step * period), Digits, period);
            if (CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected), Encoding.ASCII.GetBytes(candidate)))
            {
                matchedStep = step;
                return true;
            }
        }
        return false;
    }

    public static IReadOnlyList<string> GenerateRecoveryCodes(int count = 8)
    {
        var codes = new List<string>(count);
        Span<char> raw = stackalloc char[10];
        for (int i = 0; i < count; i++)
        {
            for (int j = 0; j < raw.Length; j++) raw[j] = RecoveryAlphabet[RandomNumberGenerator.GetInt32(RecoveryAlphabet.Length)];
            codes.Add($"{new string(raw[..5])}-{new string(raw[5..])}");
        }
        return codes;
    }

    public static string NormalizeRecoveryCode(string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) return "";
        var normalized = new StringBuilder();
        foreach (char c in code.ToUpperInvariant())
            if (char.IsLetterOrDigit(c)) normalized.Append(c);
        return normalized.ToString();
    }

    public static string OtpAuthUri(string userName, string secret, string issuer = "Waypoint Web") =>
        $"otpauth://totp/{Uri.EscapeDataString(issuer + ":" + userName)}?secret={Uri.EscapeDataString(secret)}&issuer={Uri.EscapeDataString(issuer)}&algorithm=SHA1&digits={Digits}&period={PeriodSeconds}";

    public static string Base32Encode(ReadOnlySpan<byte> data)
    {
        var result = new StringBuilder((data.Length * 8 + 4) / 5);
        int buffer = 0, bits = 0;
        foreach (byte b in data)
        {
            buffer = (buffer << 8) | b;
            bits += 8;
            while (bits >= 5)
            {
                result.Append(Base32Alphabet[(buffer >> (bits - 5)) & 31]);
                bits -= 5;
            }
        }
        if (bits > 0) result.Append(Base32Alphabet[(buffer << (5 - bits)) & 31]);
        return result.ToString();
    }

    public static byte[] Base32Decode(string value)
    {
        var cleaned = new StringBuilder();
        foreach (char c in value)
        {
            if (char.IsWhiteSpace(c) || c == '-' || c == '=') continue;
            cleaned.Append(char.ToUpperInvariant(c));
        }
        var bytes = new List<byte>(cleaned.Length * 5 / 8);
        int buffer = 0, bits = 0;
        foreach (char c in cleaned.ToString())
        {
            int index = Base32Alphabet.IndexOf(c);
            if (index < 0) throw new FormatException("Invalid Base32 character.");
            buffer = (buffer << 5) | index;
            bits += 5;
            if (bits >= 8)
            {
                bytes.Add((byte)((buffer >> (bits - 8)) & 0xff));
                bits -= 8;
            }
        }
        return [.. bytes];
    }
}

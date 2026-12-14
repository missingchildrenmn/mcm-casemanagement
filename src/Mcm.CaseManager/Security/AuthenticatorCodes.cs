using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Mcm.CaseManager.Security;

/// <summary>
/// Authenticator-app codes (SEC-1): time-based one-time passwords as in RFC 6238, the kind
/// Microsoft Authenticator, Google Authenticator and others make. HMAC-SHA1, 6 digits, a new
/// code every 30 seconds; a code from the step before or after is accepted, for clock drift.
/// </summary>
public static class AuthenticatorCodes
{
    public const int Digits = 6;
    public const int StepSeconds = 30;
    private const string Base32Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    /// <summary>A new 160-bit secret (RFC 4226's recommended length).</summary>
    public static byte[] NewSecret() => RandomNumberGenerator.GetBytes(20);

    public static long StepAt(DateTimeOffset time) => time.ToUnixTimeSeconds() / StepSeconds;

    /// <summary>The code for one time step.</summary>
    public static string CodeAt(byte[] secret, long step)
    {
        ArgumentNullException.ThrowIfNull(secret);
        Span<byte> counter = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(counter, step);
        Span<byte> hash = stackalloc byte[20];
        HMACSHA1.HashData(secret, counter, hash);
        var offset = hash[^1] & 0x0f;
        var value = ((hash[offset] & 0x7f) << 24) | (hash[offset + 1] << 16) | (hash[offset + 2] << 8) | hash[offset + 3];
        return (value % 1_000_000).ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// The time step a code matches (now, or one step either side), or null. The caller records
    /// the step so the same code can't be used again.
    /// </summary>
    public static long? Match(byte[] secret, string? code, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(secret);
        var entered = Normalize(code);
        if (entered.Length != Digits)
            return null;
        var current = StepAt(now);
        long? matched = null;
        // Every step is checked, so the time taken doesn't say which one matched.
        for (var step = current - 1; step <= current + 1; step++)
        {
            if (CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(CodeAt(secret, step)), Encoding.ASCII.GetBytes(entered)))
                matched ??= step;
        }
        return matched;
    }

    /// <summary>The digits of what was typed: spaces and dashes are ignored.</summary>
    public static string Normalize(string? code)
        => code is null ? string.Empty : new string([.. code.Where(c => c is not (' ' or '-'))]);

    /// <summary>The secret as people type it into an authenticator app (Base32, in groups of four).</summary>
    public static string ToBase32(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        var sb = new StringBuilder();
        int buffer = 0, bits = 0;
        foreach (var b in data)
        {
            buffer = (buffer << 8) | b;
            bits += 8;
            while (bits >= 5)
            {
                sb.Append(Base32Alphabet[(buffer >> (bits - 5)) & 31]);
                bits -= 5;
            }
        }
        if (bits > 0)
            sb.Append(Base32Alphabet[(buffer << (5 - bits)) & 31]);
        return sb.ToString();
    }

    public static string Grouped(string base32)
    {
        ArgumentNullException.ThrowIfNull(base32);
        return string.Join(' ', Enumerable.Range(0, (base32.Length + 3) / 4).Select(i => base32.Substring(i * 4, Math.Min(4, base32.Length - (i * 4)))));
    }

    /// <summary>
    /// The otpauth:// link an authenticator app reads from the QR code. The label is the app's
    /// name and the user's name, so they can tell it apart in their app.
    /// </summary>
    public static string SetupUri(string issuer, string accountName, byte[] secret)
    {
        ArgumentNullException.ThrowIfNull(issuer);
        ArgumentNullException.ThrowIfNull(accountName);
        var label = Uri.EscapeDataString(issuer) + ":" + Uri.EscapeDataString(accountName);
        return $"otpauth://totp/{label}?secret={ToBase32(secret)}&issuer={Uri.EscapeDataString(issuer)}&algorithm=SHA1&digits={Digits}&period={StepSeconds}";
    }
}

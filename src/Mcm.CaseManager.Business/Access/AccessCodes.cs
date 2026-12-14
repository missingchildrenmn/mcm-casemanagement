using System.Security.Cryptography;
using System.Text;

namespace Mcm.CaseManager.Business.Access;

/// <summary>
/// Access codes (ADM-6): ten characters from an alphabet without look-alikes (no 0/O, 1/I/L),
/// shown as XXXXX-XXXXX, about 49 bits of randomness. Only a SHA-256 hash is stored; with the
/// lockout (5 wrong codes an hour per account) guessing is hopeless.
/// </summary>
public static class AccessCodes
{
    private const string Alphabet = "ABCDEFGHJKMNPQRSTUVWXYZ23456789";
    private const int Length = 10;

    public static string Generate()
    {
        var chars = new char[Length];
        for (var i = 0; i < Length; i++)
            chars[i] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
        return new string(chars, 0, 5) + "-" + new string(chars, 5, 5);
    }

    /// <summary>The stored form of a code as someone typed it: case, spaces and dashes don't matter.</summary>
    public static byte[] Hash(string? typed)
    {
        var normalized = Normalize(typed);
        return SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
    }

    public static string Normalize(string? typed)
    {
        var sb = new StringBuilder(Length);
        foreach (var c in (typed ?? string.Empty).ToUpperInvariant())
        {
            if (c is '-' or ' ' or '\t')
                continue;
            sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>True when the text could be a code at all (saves a wasted attempt on a typo).</summary>
    public static bool LooksValid(string? typed)
    {
        var normalized = Normalize(typed);
        return normalized.Length == Length && normalized.All(Alphabet.Contains);
    }
}

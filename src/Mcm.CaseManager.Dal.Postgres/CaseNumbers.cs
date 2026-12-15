using System.Globalization;
using System.Text.RegularExpressions;
using Dapper;

namespace Mcm.CaseManager.Dal.Postgres;

/// <summary>
/// Case numbers, YY-MMDD-NN for the day the case opened in MCM's time zone (CASE-2). Numbers are
/// given out one at a time, as one more than the day's highest, so two cases opened at once can't
/// get the same one and a missing number is never reused; past 99 the last part grows. A case
/// back-entered from paper keeps its paper number (HIST-1), which later numbers then go past.
/// </summary>
internal static partial class CaseNumbers
{
    [GeneratedRegex(@"^(\d{2})-(\d{4})-\d{2,}$")]
    private static partial Regex PaperNumber();

    /// <summary>Takes the numbering lock for the rest of the transaction.</summary>
    public static Task LockAsync(DbSession s, CancellationToken ct)
        => s.Connection.ExecuteAsync(s.Command("SELECT pg_advisory_xact_lock(hashtext('mcm.case.number'))", null, ct));

    /// <summary>The next number for <paramref name="day"/>; call after <see cref="LockAsync"/>.</summary>
    public static async Task<string> NextAsync(DbSession s, DateOnly day, CancellationToken ct)
    {
        var prefix = day.ToString("yy-MMdd", CultureInfo.InvariantCulture);
        var last = await s.Connection.ExecuteScalarAsync<int>(s.Command("""
            SELECT coalesce(max(split_part(number, '-', 3)::int), 0) FROM mcm.case_file
             WHERE number ~ ('^' || @prefix || '-[0-9]{2,}$')
            """, new { prefix }, ct));
        return $"{prefix}-{last + 1:00}";
    }

    /// <summary>
    /// A paper case number in the YY-MMDD-NN form, with a real date; null when it isn't one.
    /// Spaces are trimmed.
    /// </summary>
    public static string? CheckPaperNumber(string number)
    {
        var n = number.Trim();
        var match = PaperNumber().Match(n);
        return match.Success && DateOnly.TryParseExact(match.Groups[1].Value + match.Groups[2].Value, "yyMMdd",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
            ? n : null;
    }
}

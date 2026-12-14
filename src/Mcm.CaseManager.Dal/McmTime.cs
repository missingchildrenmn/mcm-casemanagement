using System.Globalization;

namespace Mcm.CaseManager.Dal;

/// <summary>
/// MCM works in Minnesota time. The database stores UTC (timestamptz); dates shown to people and
/// the date in case and inquiry numbers (YY-MMDD-NN) use this zone, whatever zone the server runs in.
/// </summary>
public static class McmTime
{
    public static TimeZoneInfo Zone { get; } = TimeZoneInfo.FindSystemTimeZoneById("America/Chicago");

    public static DateTimeOffset ToLocal(DateTimeOffset value) => TimeZoneInfo.ConvertTime(value, Zone);

    public static DateOnly LocalDate(DateTimeOffset value) => DateOnly.FromDateTime(ToLocal(value).DateTime);

    /// <summary>Midnight at the start of a Minnesota day, as an instant (DST-aware).</summary>
    public static DateTimeOffset StartOfDay(DateOnly day)
    {
        var local = day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        return new DateTimeOffset(local, Zone.GetUtcOffset(local));
    }

    /// <summary>A date as shown in the app, for example 3/7/2026.</summary>
    public static string FormatDate(DateTimeOffset value) =>
        ToLocal(value).ToString("M/d/yyyy", CultureInfo.InvariantCulture);
}

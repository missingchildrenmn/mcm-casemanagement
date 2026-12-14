using System.Globalization;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Components.Access;

/// <summary>Display helpers for the users and access screens.</summary>
public static class AccessText
{
    /// <summary>A UTC time from the database, in MCM's time zone.</summary>
    public static string When(DateTime utc)
        => McmTime.ToLocal(new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)))
            .ToString("M/d/yyyy h:mm tt", CultureInfo.InvariantCulture);

    public static string When(DateTime? utc) => utc is { } value ? When(value) : "never";
}

using Dapper;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Dal.Postgres;

/// <summary>
/// The columns <see cref="MissingPersonDetails"/> has in both <c>mcm.inquiry_intake_form</c> and
/// <c>mcm.missing_person_profile</c>, so the two are read, saved and copied from one list.
/// </summary>
internal static class DetailsSql
{
    /// <param name="Describes">
    /// Describes the person rather than one disappearance, so a later case about them starts with it (CASE-5).
    /// </param>
    private sealed record Field(string Column, string Property, int MaxLength, bool Describes);

    private static readonly Field[] Fields =
    [
        new("sex", nameof(MissingPersonDetails.Sex), 200, true),
        new("gender_identity", nameof(MissingPersonDetails.GenderIdentity), 200, true),
        new("complexion", nameof(MissingPersonDetails.Complexion), 200, true),
        new("race_ethnicity", nameof(MissingPersonDetails.RaceEthnicity), 200, true),
        new("tribal_affiliation", nameof(MissingPersonDetails.TribalAffiliation), 200, true),
        new("height", nameof(MissingPersonDetails.Height), 200, true),
        new("weight", nameof(MissingPersonDetails.Weight), 200, true),
        new("build", nameof(MissingPersonDetails.Build), 200, true),
        new("hair", nameof(MissingPersonDetails.Hair), 200, true),
        new("eyes", nameof(MissingPersonDetails.Eyes), 200, true),
        new("last_seen_text", nameof(MissingPersonDetails.LastSeenText), 200, false),
        new("glasses", nameof(MissingPersonDetails.Glasses), 200, true),
        new("contact_lenses", nameof(MissingPersonDetails.ContactLenses), 200, true),
        new("braces", nameof(MissingPersonDetails.Braces), 200, true),
        new("retainer", nameof(MissingPersonDetails.Retainer), 200, true),
        new("photo_available", nameof(MissingPersonDetails.PhotoAvailable), 200, false),
        new("dental", nameof(MissingPersonDetails.Dental), 4000, true),
        new("tattoos_piercings", nameof(MissingPersonDetails.TattoosPiercings), 4000, true),
        new("scars_birthmarks", nameof(MissingPersonDetails.ScarsBirthmarks), 4000, true),
        new("distinguishing_features", nameof(MissingPersonDetails.DistinguishingFeatures), 4000, true),
        new("clothing", nameof(MissingPersonDetails.Clothing), 4000, false),
        new("last_seen_location", nameof(MissingPersonDetails.LastSeenLocation), 4000, false),
        new("with_someone", nameof(MissingPersonDetails.WithSomeone), 4000, false),
        new("likely_with_now", nameof(MissingPersonDetails.LikelyWithNow), 4000, false),
        new("high_risk_activity", nameof(MissingPersonDetails.HighRiskActivity), 4000, false),
        new("missing_before", nameof(MissingPersonDetails.MissingBefore), 4000, false),
        new("risk_notes", nameof(MissingPersonDetails.RiskNotes), 4000, true),
        new("abuse_history", nameof(MissingPersonDetails.AbuseHistory), 4000, true),
        new("drugs_alcohol", nameof(MissingPersonDetails.DrugsAlcohol), 4000, true),
        new("school", nameof(MissingPersonDetails.School), 4000, true),
        new("associates", nameof(MissingPersonDetails.Associates), 4000, true),
        new("associates_criminal", nameof(MissingPersonDetails.AssociatesCriminal), 4000, true),
        new("circumstances", nameof(MissingPersonDetails.Circumstances), 20000, false),
        new("last_seen_at", nameof(MissingPersonDetails.LastSeenUtc), 0, false),
    ];

    public static readonly string Columns = string.Join(", ", Fields.Select(f => f.Column));

    public static readonly string Values = string.Join(", ", Fields.Select(f => "@" + f.Property));

    public static readonly string Assignments = string.Join(", ", Fields.Select(f => $"{f.Column} = @{f.Property}"));

    public static readonly string ExcludedAssignments = string.Join(", ", Fields.Select(f => $"{f.Column} = excluded.{f.Column}"));

    public static string Select(string alias) => string.Join(", ", Fields.Select(f => $"{alias}.{f.Column} AS \"{f.Property}\""));

    /// <summary>
    /// The profile's own values. Until someone has saved it, what it lacks of the description comes
    /// from an earlier one.
    /// </summary>
    public static string SelectOrEarlier(string profile, string earlier) => string.Join(", ", Fields.Select(f => f.Describes
        ? $"CASE WHEN {profile}.id IS NULL OR {profile}.from_intake THEN coalesce({profile}.{f.Column}, {earlier}.{f.Column}) ELSE {profile}.{f.Column} END AS \"{f.Property}\""
        : $"{profile}.{f.Column} AS \"{f.Property}\""));

    /// <summary>True when an earlier profile's description fills something the profile lacks.</summary>
    public static string TakesEarlier(string profile, string earlier) => $"(({profile}.id IS NULL AND {earlier}.id IS NOT NULL) OR ({profile}.from_intake AND ("
        + string.Join(" OR ", Fields.Where(f => f.Describes).Select(f => $"({profile}.{f.Column} IS NULL AND {earlier}.{f.Column} IS NOT NULL)")) + ")))";

    /// <summary>True when anything is filled in.</summary>
    public static string AnyFilled(string alias) => "num_nonnulls(" + string.Join(", ", Fields.Select(f => $"{alias}.{f.Column}")) + ") > 0";

    /// <summary>Adds the values, trimmed, with blanks as null; refuses a time in the future or text that is too long.</summary>
    public static void AddTo(DynamicParameters args, MissingPersonDetails details)
    {
        if (details.LastSeenAt > DateTimeOffset.UtcNow.AddMinutes(5))
            throw new ChangeRefusedException("The last-seen time can't be in the future.");
        foreach (var field in Fields)
        {
            var value = typeof(MissingPersonDetails).GetProperty(field.Property)!.GetValue(details);
            if (value is string text)
            {
                text = text.Trim();
                if (text.Length > field.MaxLength)
                    throw new ChangeRefusedException("Some of the text is too long.");
                value = text.Length == 0 ? null : text;
            }
            args.Add(field.Property, value);
        }
    }
}

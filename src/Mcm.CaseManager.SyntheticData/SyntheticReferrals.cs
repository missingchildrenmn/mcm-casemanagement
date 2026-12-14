using Bogus;
using Dapper;
using Npgsql;

namespace Mcm.CaseManager.SyntheticData;

/// <summary>
/// Synthetic referrals (REF-1): on every other case, by its lead, to one of the organizations,
/// naming a professional there as the contact when there is one; some have moved on from "sent".
/// </summary>
internal static class SyntheticReferrals
{
    private static readonly string[] Reasons =
    [
        "Synthetic: family asked for counseling support while the search goes on.",
        "Synthetic: needs help with housing after leaving home.",
        "Synthetic: referred for legal advice on custody questions.",
        "Synthetic: connected with a youth drop-in program near the last known location.",
    ];

    private static readonly (string Status, string? Outcome)[] Progress =
    [
        ("sent", null),
        ("accepted", null),
        ("completed", "Synthetic: the family met with them twice and found it helpful."),
        ("declined", "Synthetic: outside their service area; they suggested another program."),
    ];

    public static async Task<int> AddAsync(NpgsqlConnection connection, NpgsqlTransaction tx, int seed, CancellationToken ct)
    {
        var random = new Randomizer(seed);
        var cases = (await connection.QueryAsync<(Guid Id, DateTime Opened, Guid? Lead)>(new CommandDefinition("""
            SELECT c.id, c.opened_at,
                   (SELECT a.user_id FROM mcm.case_assignment a WHERE a.case_id = c.id AND a.is_lead AND a.ended_at IS NULL LIMIT 1)
              FROM mcm.case_file c ORDER BY c.opened_at
            """, transaction: tx, cancellationToken: ct))).ToList();
        var organizations = (await connection.QueryAsync<Guid>(new CommandDefinition(
            "SELECT id FROM mcm.organization WHERE NOT retired ORDER BY name", transaction: tx, cancellationToken: ct))).ToList();
        if (cases.Count == 0 || organizations.Count == 0)
            return 0;
        var contacts = (await connection.QueryAsync<(Guid Organization, Guid Person)>(new CommandDefinition("""
            SELECT o.organization_id, o.person_id FROM mcm.person_organization o
              JOIN mcm.person p ON p.id = o.person_id AND p.merged_into IS NULL
             WHERE o.to_on IS NULL ORDER BY o.organization_id, o.person_id
            """, transaction: tx, cancellationToken: ct))).ToList();

        var count = 0;
        var now = DateTime.UtcNow;
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(now, TimeZoneInfo.FindSystemTimeZoneById("America/Chicago")));
        for (var i = 0; i < cases.Count; i += 2)
        {
            var (caseId, opened, lead) = cases[i];
            var organization = organizations[i / 2 % organizations.Count];
            var atOrganization = contacts.Where(c => c.Organization == organization).Select(c => c.Person).ToList();
            Guid? contact = atOrganization.Count > 0 && i % 3 != 0 ? random.ListItem(atOrganization) : null;
            var referredOn = DateOnly.FromDateTime(opened).AddDays(random.Int(1, 10));
            if (referredOn > today)
                referredOn = today;
            var (status, outcome) = Progress[i / 2 % Progress.Length];
            var id = await connection.ExecuteScalarAsync<Guid>(new CommandDefinition("""
                INSERT INTO mcm.referral (case_id, organization_id, contact_person_id, referred_on, reason, status, outcome, recorded_by)
                VALUES (@caseId, @organization, @contact, @referredOn, @reason, @status, @outcome, @lead)
                RETURNING id
                """, new
            {
                caseId,
                organization,
                contact,
                referredOn = referredOn.ToDateTime(TimeOnly.MinValue),
                reason = random.ArrayElement(Reasons),
                status,
                outcome,
                lead,
            }, tx, cancellationToken: ct));
            var sentAt = referredOn.ToDateTime(new TimeOnly(15, 0), DateTimeKind.Utc);
            if (sentAt > now.AddMinutes(-30))
                sentAt = now.AddMinutes(-30);
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO mcm.referral_status_history (referral_id, from_status, to_status, changed_at, changed_by)
                VALUES (@id, NULL, 'sent', @sentAt, @lead)
                """, new { id, sentAt, lead }, tx, cancellationToken: ct));
            if (status != "sent")
            {
                var changedAt = sentAt.AddDays(random.Int(1, 5));
                if (changedAt > now.AddMinutes(-5))
                    changedAt = now.AddMinutes(-5);
                await connection.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO mcm.referral_status_history (referral_id, from_status, to_status, note, changed_at, changed_by)
                    VALUES (@id, 'sent', @status, @note, @changedAt, @lead)
                    """, new { id, status, note = "Synthetic: heard back by phone.", changedAt, lead }, tx, cancellationToken: ct));
            }
            count++;
        }
        return count;
    }
}

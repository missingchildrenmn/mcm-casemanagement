using Bogus;
using Dapper;
using Npgsql;

namespace Mcm.CaseManager.SyntheticData;

/// <summary>
/// Synthetic organizations (REF-3) and professionals (PRO-1): invented agencies with example.org
/// addresses and 555 numbers, a few people connected to them with work contact details, and a
/// general note (PRO-6).
/// </summary>
internal static class SyntheticProfessionals
{
    private static readonly (string Name, string Kind, string Phone, string Email)[] Organizations =
    [
        ("Example County Sheriff", "law_enforcement", "555-0140", "records@sheriff.example.org"),
        ("Sample City Police Department", "law_enforcement", "555-0141", "missingpersons@police.example.org"),
        ("Example County Child Protection", "county_cps", "555-0142", "intake@cps.example.org"),
        ("Sample Legal Aid", "legal_aid", "555-0143", "help@legalaid.example.org"),
        ("Example Daily News", "news_outlet", "555-0144", "newsdesk@news.example.org"),
    ];

    private static readonly (int Organization, string Type, string Title)[] Professionals =
    [
        (0, "Detective", "Detective, missing persons"),
        (1, "Officer", "Patrol officer"),
        (2, "CPS worker", "Intake social worker"),
        (3, "Attorney", "Staff attorney"),
        (4, "Journalist", "Reporter"),
    ];

    public static async Task<int> AddAsync(NpgsqlConnection connection, NpgsqlTransaction tx, int seed, CancellationToken ct)
    {
        var faker = new Faker("en_US") { Random = new Randomizer(seed) };
        var organizations = new List<Guid>();
        foreach (var (name, kind, phone, email) in Organizations)
            organizations.Add(await connection.ExecuteScalarAsync<Guid>(new CommandDefinition("""
                INSERT INTO mcm.organization (name, kind, phone, email, notes)
                VALUES (@name, @kind, @phone, @email, 'Synthetic organization.')
                RETURNING id
                """, new { name, kind, phone, email }, tx, cancellationToken: ct)));

        var writer = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition("""
            SELECT u.id FROM mcm.app_user u JOIN mcm.app_user_role r ON r.user_id = u.id
             WHERE r.role = 'case_worker' AND u.status = 'active' ORDER BY u.display_name LIMIT 1
            """, transaction: tx, cancellationToken: ct));
        var count = 0;
        for (var i = 0; i < Professionals.Length; i++)
        {
            var (organization, type, title) = Professionals[i];
            var given = faker.Name.FirstName();
            var family = faker.Name.LastName();
            var person = await connection.ExecuteScalarAsync<Guid>(new CommandDefinition(
                "INSERT INTO mcm.person (given_name, family_name, notes) VALUES (@given, @family, 'Synthetic professional.') RETURNING id",
                new { given, family }, tx, cancellationToken: ct));
            var connectionId = await connection.ExecuteScalarAsync<Guid>(new CommandDefinition("""
                INSERT INTO mcm.person_organization (person_id, organization_id, title, professional_type_id, from_on)
                VALUES (@person, @organization, @title, (SELECT id FROM mcm.professional_type WHERE name = @type), DATE '2022-01-10')
                RETURNING id
                """, new { person, organization = organizations[organization], title, type }, tx, cancellationToken: ct));
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO mcm.contact_method (person_id, kind, value, safety, is_preferred, person_organization_id)
                VALUES (@person, 'phone', @phone, 'safe', true, @connectionId),
                       (@person, 'email', @email, 'safe', false, @connectionId)
                """, new
            {
                person,
                phone = $"555-01{50 + i}",
                email = $"{given.ToLowerInvariant()}.{family.ToLowerInvariant()}@{Organizations[organization].Email.Split('@')[1]}",
                connectionId,
            }, tx, cancellationToken: ct));
            if (i == 0 && writer is { } author)
                await connection.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO mcm.professional_note (person_id, text, written_by)
                    VALUES (@person, 'Handles missing-person cases for the county. Prefers email; answers quickly after hours.', @author)
                    """, new { person, author }, tx, cancellationToken: ct));
            count++;
        }
        // A past connection: someone who moved from one agency to another.
        var moved = await connection.ExecuteScalarAsync<Guid>(new CommandDefinition(
            "SELECT person_id FROM mcm.person_organization WHERE organization_id = @organization LIMIT 1",
            new { organization = organizations[1] }, tx, cancellationToken: ct));
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO mcm.person_organization (person_id, organization_id, title, professional_type_id, from_on, to_on)
            VALUES (@moved, @organization, 'Deputy', (SELECT id FROM mcm.professional_type WHERE name = 'Officer'), DATE '2018-05-01', DATE '2021-12-31')
            """, new { moved, organization = organizations[0] }, tx, cancellationToken: ct));
        return count;
    }
}

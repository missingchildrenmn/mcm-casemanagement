using Bogus;
using Dapper;
using Npgsql;

namespace Mcm.CaseManager.SyntheticData;

/// <summary>
/// Fake people for trying search, duplicate warnings and contact safety (PER-1 to PER-5,
/// PER-11). Names come from Bogus; phone numbers use the fictional 555-01xx range; emails use
/// example.org. A few near-duplicate pairs are included on purpose, so the duplicate warning
/// can be seen.
/// </summary>
internal static class SyntheticPeople
{
    public const int PersonCount = 60;

    private static readonly string[] AreaCodes = ["612", "651", "763", "952", "320", "507", "218"];

    private static readonly string[] Instructions =
    [
        "Texts only", "No voicemail", "After 6 pm", "Weekdays only", "Ask for her by first name",
        "Call the landline, not the cell", "Email first, then call",
    ];

    private static readonly string[] AliasKinds = ["alias", "nickname", "former", "other"];

    public static async Task<int> AddAsync(NpgsqlConnection connection, NpgsqlTransaction tx, int seed, CancellationToken ct)
    {
        var random = new Randomizer(seed);
        var fakers = new[] { new Faker("en_US"), new Faker("es_MX"), new Faker("en_US"), new Faker("fr") };
        foreach (var f in fakers)
            f.Random = random;

        var languages = (await connection.QueryAsync<(Guid Id, string Name)>(new CommandDefinition(
            "SELECT id, name FROM mcm.language WHERE NOT retired", transaction: tx, cancellationToken: ct)))
            .ToDictionary(l => l.Name, l => l.Id);
        string[] otherLanguages = ["Somali", "Hmong", "Karen", "Vietnamese", "Oromo", "Arabic", "American Sign Language", "Russian"];

        var phoneCounter = 0;
        string NextPhone() => $"{random.ArrayElement(AreaCodes)}-555-01{phoneCounter++ % 100:00}";

        var created = new List<(Guid Id, string Given, string Family, DateTime? Dob, string? Phone)>();
        for (var i = 0; i < PersonCount; i++)
        {
            var f = fakers[i % fakers.Length];
            var isChild = random.Bool(0.35f);
            var given = f.Name.FirstName();
            var family = f.Name.LastName();
            DateTime? dob = null;
            int? birthYear = null;
            if (random.Bool(0.7f))
                dob = isChild
                    ? f.Date.Between(new DateTime(2009, 1, 1), new DateTime(2022, 12, 31)).Date
                    : f.Date.Between(new DateTime(1950, 1, 1), new DateTime(2004, 12, 31)).Date;
            else if (random.Bool(0.5f))
                birthYear = isChild ? random.Int(2009, 2022) : random.Int(1950, 2004);

            var id = await InsertPersonAsync(connection, tx, given, family, dob, birthYear,
                random.ArrayElement(new[] { "female", "male", "female", "male", "another", null }),
                interpreter: false, ct);

            if (random.Bool(0.25f))
                await Exec(connection, tx, "INSERT INTO mcm.person_alias (person_id, name, kind) VALUES (@id, @name, @kind)",
                    new { id, name = random.Bool() ? f.Name.FirstName() : $"{given} {f.Name.LastName()}", kind = random.ArrayElement(AliasKinds) }, ct);

            // Languages: everyone has a primary language; some need an interpreter.
            var primary = i % 4 == 1 ? "Spanish" : random.Bool(0.2f) ? random.ArrayElement(otherLanguages) : "English";
            await Exec(connection, tx, "INSERT INTO mcm.person_language (person_id, language_id, is_primary) VALUES (@id, @lang, true)",
                new { id, lang = languages[primary] }, ct);
            if (primary != "English")
            {
                var speaksEnglish = random.Bool(0.6f);
                if (speaksEnglish)
                    await Exec(connection, tx, "INSERT INTO mcm.person_language (person_id, language_id, can_interpret) VALUES (@id, @lang, @interp)",
                        new { id, lang = languages["English"], interp = random.Bool(0.3f) }, ct);
                else
                    await Exec(connection, tx, "UPDATE mcm.person SET interpreter_needed = true WHERE id = @id", new { id }, ct);
            }

            string? phone = null;
            if (!isChild || random.Bool(0.2f))
            {
                phone = NextPhone();
                var safety = random.ArrayElement(new[] { "safe", "safe", "unknown", "unsafe" });
                await Exec(connection, tx, """
                    INSERT INTO mcm.contact_method (person_id, kind, value, safety, instructions, is_preferred)
                    VALUES (@id, 'phone', @phone, @safety, @instructions, true)
                    """,
                    new { id, phone, safety, instructions = random.Bool(0.5f) ? random.ArrayElement(Instructions) : null }, ct);
                if (random.Bool(0.3f))
                    await Exec(connection, tx, "INSERT INTO mcm.contact_method (person_id, kind, value, is_current) VALUES (@id, 'phone', @old, false)",
                        new { id, old = NextPhone() }, ct);
                if (random.Bool(0.5f))
                    await Exec(connection, tx, "INSERT INTO mcm.contact_method (person_id, kind, value, safety) VALUES (@id, 'email', @email, @safety)",
                        new { id, email = $"{f.Internet.UserName(given, family)}@example.org".ToLowerInvariant(), safety = random.ArrayElement(new[] { "safe", "unknown" }) }, ct);
                if (random.Bool(0.3f))
                    await Exec(connection, tx, "INSERT INTO mcm.contact_method (person_id, kind, value, safety, instructions) VALUES (@id, 'address', @address, @safety, @instructions)",
                        new { id, address = $"{f.Address.StreetAddress()}, {f.Address.City()}, MN", safety = random.ArrayElement(new[] { "safe", "unsafe" }), instructions = (string?)null }, ct);
            }
            created.Add((id, given, family, dob, phone));
        }

        // Near-duplicates: the same person entered again with a misspelled name and the same
        // phone or date of birth, as happens when a caller phones back.
        var extra = 0;
        foreach (var original in created.Where(c => c.Phone is not null || c.Dob is not null).Take(4))
        {
            var given = Misspell(original.Given);
            var id = await InsertPersonAsync(connection, tx, given, original.Family, original.Dob, null, null, false, ct);
            if (original.Phone is not null)
                await Exec(connection, tx, "INSERT INTO mcm.contact_method (person_id, kind, value) VALUES (@id, 'phone', @phone)",
                    new { id, phone = original.Phone.Replace("-", " ", StringComparison.Ordinal) }, ct);
            extra++;
        }

        return created.Count + extra;
    }

    private static string Misspell(string name)
        => name.Length > 3 ? name.Remove(name.Length / 2, 1) : name + "e";

    private static async Task<Guid> InsertPersonAsync(NpgsqlConnection connection, NpgsqlTransaction tx, string given, string family,
        DateTime? dob, int? birthYear, string? gender, bool interpreter, CancellationToken ct)
        => await connection.ExecuteScalarAsync<Guid>(new CommandDefinition("""
            INSERT INTO mcm.person (given_name, family_name, birth_date, birth_year, gender, interpreter_needed)
            VALUES (@given, @family, @dob::date, @birthYear, @gender, @interpreter) RETURNING id
            """,
            new { given, family, dob = dob?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), birthYear, gender, interpreter },
            tx, cancellationToken: ct));

    private static Task Exec(NpgsqlConnection connection, NpgsqlTransaction tx, string sql, object args, CancellationToken ct)
        => connection.ExecuteAsync(new CommandDefinition(sql, args, tx, cancellationToken: ct));
}

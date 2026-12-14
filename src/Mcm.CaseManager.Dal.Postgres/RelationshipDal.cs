using Dapper;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Dal.Postgres;

/// <summary>
/// Relationships between people (PER-7). Each row is client data about both people, so it is
/// shown and changed only where the user may see the client data of both.
/// </summary>
public sealed class RelationshipDal(DbSessionFactory sessions) : IRelationshipDal
{
    private const string NameSql =
        "coalesce(nullif(concat_ws(' ', nullif(o.given_name, ''), nullif(o.family_name, '')), ''), '(no name)')";

    /// <summary>A person whose client data the user may see and whose record may change.</summary>
    private const string OpenPersonSql =
        "p.merged_into IS NULL AND mcm.can_see_person(@userId, p.id) AND mcm.can_see_client_data(@userId, p.id)";

    public async Task<PersonRelationshipsData?> ListAsync(Guid personId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var canSee = await s.Connection.ExecuteScalarAsync<bool>(s.Command($"""
            SELECT EXISTS (SELECT 1 FROM mcm.person p WHERE p.id = @personId AND {OpenPersonSql})
            """, new { personId, userId = s.UserId }, ct));
        if (!canSee)
        {
            await s.CommitAsync(ct);
            return null;
        }
        var rows = await s.Connection.QueryAsync<Row>(s.Command($"""
            SELECT r.id AS "Id", o.id AS "OtherPersonId", {NameSql} AS "OtherName",
                   mcm.relationship_label(r.kind, r.person_a_id = @personId) AS "Label", r.notes AS "Notes",
                   mcm.shows_do_not_disclose(@userId, o.id) AS "OtherDoNotDisclose"
              FROM mcm.person_relationship r
              JOIN mcm.person o ON o.id = CASE WHEN r.person_a_id = @personId THEN r.person_b_id ELSE r.person_a_id END
             WHERE (r.person_a_id = @personId OR r.person_b_id = @personId)
               AND mcm.can_see_person(@userId, o.id) AND mcm.can_see_client_data(@userId, o.id)
             ORDER BY r.kind IN ('parent', 'guardian') DESC, {NameSql}, r.id
            """, new { personId, userId = s.UserId }, ct));
        await s.CommitAsync(ct);
        return new PersonRelationshipsData([.. rows.Select(r => new RelationshipData(r.Id, r.OtherPersonId, r.OtherName, r.Label, r.Notes, r.OtherDoNotDisclose))]);
    }

    public async Task<Guid> AddAsync(Guid personId, Guid otherPersonId, string relation, string? notes, CancellationToken ct = default)
    {
        var parsed = Relations.Parse(relation) ?? throw new ChangeRefusedException("Choose how they are related.");
        notes = string.IsNullOrWhiteSpace(notes) ? null : notes.Trim();
        if (notes?.Length > 2000)
            throw new ChangeRefusedException("The notes are too long.");
        if (parsed.Kind == "other" && notes is null)
            throw new ChangeRefusedException("Say in the notes how they are related.");
        if (personId == otherPersonId)
            throw new ChangeRefusedException("A person can't be related to themselves.");
        var (a, b) = parsed.ThisIsA ? (personId, otherPersonId) : (otherPersonId, personId);
        await using var s = await sessions.BeginAsync(ct);
        // Locked so a merge (which locks both its records for update) can't move one of them away
        // between this check and the insert; a merge that got there first is seen as merged.
        var both = await s.Connection.ExecuteScalarAsync<int>(s.Command($"""
            SELECT count(*) FROM (SELECT 1 FROM mcm.person p WHERE p.id IN (@personId, @otherPersonId) AND {OpenPersonSql}
                                  ORDER BY p.id FOR KEY SHARE) x
            """, new { personId, otherPersonId, userId = s.UserId }, ct));
        if (both != 2)
            throw new RecordNotFoundException("One of the people doesn't exist, or you can't change their record.");
        if (parsed.Kind is "parent" or "guardian"
            && await s.Connection.ExecuteScalarAsync<bool>(s.Command("""
                SELECT EXISTS (SELECT 1 FROM mcm.person_relationship WHERE person_a_id = @b AND person_b_id = @a AND kind = @kind)
                """, new { a, b, kind = parsed.Kind }, ct)))
            throw new ChangeRefusedException("The opposite relationship is already recorded: remove it first if it was a mistake.");
        var id = await s.Connection.QuerySingleOrDefaultAsync<Guid?>(s.Command("""
            INSERT INTO mcm.person_relationship (person_a_id, person_b_id, kind, notes)
            VALUES (@a, @b, @kind, @notes)
            ON CONFLICT DO NOTHING
            RETURNING id
            """, new { a, b, kind = parsed.Kind, notes }, ct))
            ?? throw new ChangeRefusedException("That relationship is already recorded.");
        await s.CommitAsync(ct);
        return id;
    }

    public async Task DeleteAsync(Guid personId, Guid relationshipId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var removed = await s.Connection.ExecuteAsync(s.Command($"""
            DELETE FROM mcm.person_relationship r
             WHERE r.id = @relationshipId AND @personId IN (r.person_a_id, r.person_b_id)
               AND (SELECT count(*) FROM mcm.person p WHERE p.id IN (r.person_a_id, r.person_b_id) AND {OpenPersonSql}) = 2
            """, new { relationshipId, personId, userId = s.UserId }, ct));
        if (removed == 0)
            throw new RecordNotFoundException("That relationship isn't on this person's record any more, or you can't change it.");
        await s.CommitAsync(ct);
    }

    private sealed class Row
    {
        public Guid Id { get; set; }
        public Guid OtherPersonId { get; set; }
        public string OtherName { get; set; } = string.Empty;
        public string Label { get; set; } = string.Empty;
        public string? Notes { get; set; }
        public bool OtherDoNotDisclose { get; set; }
    }
}

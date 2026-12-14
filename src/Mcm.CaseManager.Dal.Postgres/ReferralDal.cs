using Dapper;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Dal.Postgres;

/// <summary>Referrals (REF-1), read and changed only with their case or inquiry.</summary>
public sealed class ReferralDal(DbSessionFactory sessions) : IReferralDal
{
    private const string Columns = """
        r.id AS "Id", r.case_id AS "CaseId", r.inquiry_id AS "InquiryId", coalesce(c.number, i.number) AS "ParentNumber",
        r.organization_id AS "OrganizationId", g.name AS "OrganizationName", r.contact_person_id AS "ContactPersonId",
        nullif(concat_ws(' ', nullif(p.given_name, ''), nullif(p.family_name, '')), '') AS "ContactName",
        r.referred_on AS "ReferredOn", r.reason AS "Reason", r.status AS "Status", r.outcome AS "Outcome",
        u.display_name AS "RecordedByName", mcm.can_edit_referral(@userId, r.id) AS "CanEdit", r.xmin::text::bigint AS "Version"
        """;

    private const string From = """
          FROM mcm.referral r
          JOIN mcm.organization g ON g.id = r.organization_id
          LEFT JOIN mcm.person p ON p.id = r.contact_person_id
          LEFT JOIN mcm.case_file c ON c.id = r.case_id
          LEFT JOIN mcm.inquiry i ON i.id = r.inquiry_id
          LEFT JOIN mcm.app_user u ON u.id = r.recorded_by
        """;

    public async Task<IReadOnlyList<ReferralData>?> ListAsync(RecordRef record, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        await using var s = await sessions.BeginAsync(ct);
        if (await ParentAsync(s, record, ct) is null)
        {
            await s.CommitAsync(ct);
            return null;
        }
        var rows = await s.Connection.QueryAsync<Row>(s.Command($"""
            SELECT {Columns} {From}
             WHERE (r.case_id = @CaseId OR r.inquiry_id = @InquiryId)
             ORDER BY r.referred_on DESC, r.created_at DESC
            """, new { record.CaseId, record.InquiryId, userId = s.UserId }, ct));
        await s.CommitAsync(ct);
        return [.. rows.Select(r => r.ToData([]))];
    }

    public async Task<ReferralData?> GetAsync(Guid id, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var row = await s.Connection.QuerySingleOrDefaultAsync<Row>(s.Command(
            $"SELECT {Columns} {From} WHERE r.id = @id AND mcm.can_see_referral(@userId, r.id)", new { id, userId = s.UserId }, ct));
        if (row is null)
        {
            await s.CommitAsync(ct);
            return null;
        }
        var history = await s.Connection.QueryAsync<HistoryRow>(s.Command("""
            SELECT h.from_status AS "FromStatus", h.to_status AS "ToStatus", h.note AS "Note", h.changed_at AS "ChangedAt",
                   u.display_name AS "ChangedBy"
              FROM mcm.referral_status_history h LEFT JOIN mcm.app_user u ON u.id = h.changed_by
             WHERE h.referral_id = @id ORDER BY h.changed_at, h.id
            """, new { id }, ct));
        await s.CommitAsync(ct);
        return row.ToData([.. history.Select(h => new ReferralStatusData(h.FromStatus, h.ToStatus, h.Note,
            new DateTimeOffset(DateTime.SpecifyKind(h.ChangedAt, DateTimeKind.Utc)), h.ChangedBy))]);
    }

    public async Task<(string Number, bool CanEdit)?> GetParentAsync(RecordRef record, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        await using var s = await sessions.BeginAsync(ct);
        var parent = await ParentAsync(s, record, ct);
        await s.CommitAsync(ct);
        return parent;
    }

    private static async Task<(string Number, bool CanEdit)?> ParentAsync(DbSession s, RecordRef record, CancellationToken ct)
    {
        var sql = record.Kind switch
        {
            RecordRef.Case => "SELECT number AS \"Number\", mcm.can_edit_case(@userId, id) AS \"CanEdit\" FROM mcm.case_file WHERE id = @id AND mcm.can_see_case(@userId, id)",
            RecordRef.Inquiry => "SELECT number AS \"Number\", mcm.can_edit_inquiry(@userId, id) AS \"CanEdit\" FROM mcm.inquiry WHERE id = @id AND mcm.can_see_inquiry(@userId, id)",
            _ => throw new ArgumentException("A referral is on a case or an inquiry.", nameof(record)),
        };
        var row = await s.Connection.QuerySingleOrDefaultAsync<ParentRow>(s.Command(sql, new { id = record.Id, userId = s.UserId }, ct));
        return row is null ? null : (row.Number, row.CanEdit);
    }

    public async Task<(Guid Id, long Version)> InsertAsync(ReferralData referral, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(referral);
        await using var s = await sessions.BeginAsync(ct);
        var record = RecordRef.From(null, referral.InquiryId, referral.CaseId)
            ?? throw new ChangeRefusedException("A referral is made from a case or an inquiry.");
        if (await ParentAsync(s, record, ct) is not { CanEdit: true })
            throw new RecordNotFoundException("That record doesn't exist, or you can't add referrals to it.");
        await CheckAsync(s, referral, null, ct);
        var row = await s.Connection.QuerySingleAsync<(Guid, long)>(s.Command("""
            INSERT INTO mcm.referral (case_id, inquiry_id, organization_id, contact_person_id, referred_on, reason, status, outcome, recorded_by)
            VALUES (@CaseId, @InquiryId, @OrganizationId, @ContactPersonId, @ReferredOn, @Reason, @Status, @Outcome, @userId)
            RETURNING id, xmin::text::bigint
            """, Args(referral, s.UserId), ct));
        await s.Connection.ExecuteAsync(s.Command("""
            INSERT INTO mcm.referral_status_history (referral_id, from_status, to_status, changed_by)
            VALUES (@id, NULL, @Status, @userId)
            """, new { id = row.Item1, referral.Status, userId = s.UserId }, ct));
        await s.CommitAsync(ct);
        return row;
    }

    public async Task<long> UpdateAsync(ReferralData referral, string? statusNote, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(referral);
        await using var s = await sessions.BeginAsync(ct);
        var current = await s.Connection.QuerySingleOrDefaultAsync<string?>(s.Command("""
            SELECT status FROM mcm.referral WHERE id = @Id AND mcm.can_edit_referral(@userId, id) FOR UPDATE
            """, new { referral.Id, userId = s.UserId }, ct))
            ?? throw new RecordNotFoundException("This referral doesn't exist, or you can't change it.");
        await CheckAsync(s, referral, referral.Id, ct);
        // The case or inquiry a referral belongs to never changes.
        var version = await s.Connection.QuerySingleOrDefaultAsync<long?>(s.Command("""
            UPDATE mcm.referral
               SET organization_id = @OrganizationId, contact_person_id = @ContactPersonId, referred_on = @ReferredOn,
                   reason = @Reason, status = @Status, outcome = @Outcome
             WHERE id = @Id AND xmin::text::bigint = @Version
            RETURNING xmin::text::bigint
            """, Args(referral, s.UserId), ct))
            ?? throw new ConcurrencyException("Someone else saved this referral after you opened it. Reload to see their changes, then make yours again.");
        if (current != referral.Status)
            await s.Connection.ExecuteAsync(s.Command("""
                INSERT INTO mcm.referral_status_history (referral_id, from_status, to_status, note, changed_by)
                VALUES (@Id, @current, @Status, @note, @userId)
                """, new { referral.Id, current, referral.Status, note = string.IsNullOrWhiteSpace(statusNote) ? null : statusNote.Trim(), userId = s.UserId }, ct));
        await s.CommitAsync(ct);
        return version;
    }

    public async Task<IReadOnlyList<LookupData>> ListContactChoicesAsync(Guid organizationId, Guid? referralId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        await ListAdmin.EnsureReaderAsync(s, ct);
        var rows = await s.Connection.QueryAsync<LookupData>(s.Command("""
            SELECT p.id AS "Id",
                   coalesce(nullif(concat_ws(' ', nullif(p.given_name, ''), nullif(p.family_name, '')), ''), '(no name)')
                       || coalesce(', ' || nullif(string_agg(DISTINCT o.title, '; ')
                                                      FILTER (WHERE o.to_on IS NULL OR o.to_on >= mcm.local_today()), ''), '') AS "Name",
                   NULL::text AS "Code"
              FROM mcm.person p
              JOIN mcm.person_organization o ON o.person_id = p.id AND o.organization_id = @organizationId
             WHERE p.merged_into IS NULL
               AND ((o.to_on IS NULL OR o.to_on >= mcm.local_today())
                    OR EXISTS (SELECT 1 FROM mcm.referral r WHERE r.id = @referralId AND r.contact_person_id = p.id
                                  AND mcm.can_see_referral(@userId, r.id)))
             GROUP BY p.id
             ORDER BY p.family_name, p.given_name
            """, new { organizationId, referralId, userId = s.UserId }, ct));
        await s.CommitAsync(ct);
        return [.. rows];
    }

    public async Task<IReadOnlyList<LookupData>> ListOrganizationChoicesAsync(Guid? referralId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        await ListAdmin.EnsureReaderAsync(s, ct);
        var rows = await s.Connection.QueryAsync<LookupData>(s.Command("""
            SELECT g.id AS "Id", g.name AS "Name", NULL::text AS "Code"
              FROM mcm.organization g
             WHERE NOT g.retired
                OR EXISTS (SELECT 1 FROM mcm.referral r WHERE r.id = @referralId AND r.organization_id = g.id
                              AND mcm.can_see_referral(@userId, r.id))
             ORDER BY lower(g.name)
            """, new { referralId, userId = s.UserId }, ct));
        await s.CommitAsync(ct);
        return [.. rows];
    }

    /// <summary>
    /// The organization is one on the list (a retired one only if the referral already had it),
    /// the contact is connected to it now (or already was the referral's contact there), the
    /// status is known and the date isn't in the future.
    /// </summary>
    private static async Task CheckAsync(DbSession s, ReferralData r, Guid? id, CancellationToken ct)
    {
        if (!ReferralStatuses.All.Any(x => x.Value == r.Status))
            throw new ChangeRefusedException("Choose the referral's status.");
        var ok = await s.Connection.QuerySingleAsync<(bool Organization, bool Contact, bool Date)>(s.Command("""
            SELECT EXISTS (SELECT 1 FROM mcm.organization g WHERE g.id = @OrganizationId
                              AND (NOT g.retired OR EXISTS (SELECT 1 FROM mcm.referral x WHERE x.id = @id AND x.organization_id = g.id))),
                   @ContactPersonId::uuid IS NULL
                       OR EXISTS (SELECT 1 FROM mcm.person_organization o JOIN mcm.person p ON p.id = o.person_id
                                   WHERE o.person_id = @ContactPersonId AND o.organization_id = @OrganizationId AND p.merged_into IS NULL
                                     AND (o.to_on IS NULL OR o.to_on >= mcm.local_today()))
                       OR EXISTS (SELECT 1 FROM mcm.referral x WHERE x.id = @id AND x.contact_person_id = @ContactPersonId
                                     AND x.organization_id = @OrganizationId),
                   @ReferredOn::date <= mcm.local_today()
            """, new { r.OrganizationId, r.ContactPersonId, ReferredOn = r.ReferredOn.ToDateTime(TimeOnly.MinValue), id }, ct));
        if (!ok.Organization)
            throw new ChangeRefusedException("Choose an organization from the list.");
        if (!ok.Contact)
            throw new ChangeRefusedException("The contact must be someone connected to that organization.");
        if (!ok.Date)
            throw new ChangeRefusedException("A referral can't be dated in the future.");
    }

    private static object Args(ReferralData r, Guid? userId) => new
    {
        r.Id,
        r.CaseId,
        r.InquiryId,
        r.OrganizationId,
        r.ContactPersonId,
        ReferredOn = r.ReferredOn.ToDateTime(TimeOnly.MinValue),
        Reason = string.IsNullOrWhiteSpace(r.Reason) ? null : r.Reason.Trim(),
        r.Status,
        Outcome = string.IsNullOrWhiteSpace(r.Outcome) ? null : r.Outcome.Trim(),
        r.Version,
        userId,
    };

    private sealed class ParentRow
    {
        public string Number { get; set; } = string.Empty;
        public bool CanEdit { get; set; }
    }

    private sealed class Row
    {
        public Guid Id { get; set; }
        public Guid? CaseId { get; set; }
        public Guid? InquiryId { get; set; }
        public string? ParentNumber { get; set; }
        public Guid OrganizationId { get; set; }
        public string? OrganizationName { get; set; }
        public Guid? ContactPersonId { get; set; }
        public string? ContactName { get; set; }
        public DateTime ReferredOn { get; set; }
        public string? Reason { get; set; }
        public string Status { get; set; } = string.Empty;
        public string? Outcome { get; set; }
        public string? RecordedByName { get; set; }
        public bool CanEdit { get; set; }
        public long Version { get; set; }

        public ReferralData ToData(IReadOnlyList<ReferralStatusData> history) => new(Id, CaseId, InquiryId, ParentNumber,
            OrganizationId, OrganizationName, ContactPersonId, ContactName, DateOnly.FromDateTime(ReferredOn), Reason, Status,
            Outcome, RecordedByName, CanEdit, Version, history);
    }

    private sealed class HistoryRow
    {
        public string? FromStatus { get; set; }
        public string ToStatus { get; set; } = string.Empty;
        public string? Note { get; set; }
        public DateTime ChangedAt { get; set; }
        public string? ChangedBy { get; set; }
    }
}

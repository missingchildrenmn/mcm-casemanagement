using Dapper;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Dal.Postgres;

/// <summary>Organizations (REF-3). Read by record roles and the Administrator; changed by the Administrator.</summary>
public sealed class OrganizationDal(DbSessionFactory sessions) : IOrganizationDal
{
    private const string Columns = """
        id AS "Id", name AS "Name", kind AS "Kind", phone AS "Phone", email AS "Email", address AS "Address",
        website AS "Website", notes AS "Notes", retired AS "Retired", xmin::text::bigint AS "Version"
        """;

    private const string Duplicate = "There is already an organization with that name.";

    public async Task<IReadOnlyList<OrganizationData>> ListAsync(bool includeRetired, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        await ListAdmin.EnsureReaderAsync(s, ct);
        var rows = await s.Connection.QueryAsync<Row>(s.Command($"""
            SELECT {Columns} FROM mcm.organization
             WHERE @includeRetired OR NOT retired
             ORDER BY retired, lower(name)
            """, new { includeRetired }, ct));
        await s.CommitAsync(ct);
        return [.. rows.Select(r => r.ToData())];
    }

    public async Task<OrganizationData?> GetAsync(Guid id, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        await ListAdmin.EnsureReaderAsync(s, ct);
        var row = await s.Connection.QuerySingleOrDefaultAsync<Row>(s.Command(
            $"SELECT {Columns} FROM mcm.organization WHERE id = @id", new { id }, ct));
        await s.CommitAsync(ct);
        return row?.ToData();
    }

    public async Task<(Guid Id, long Version)> InsertAsync(OrganizationData organization, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(organization);
        Check(organization);
        await using var s = await sessions.BeginAsync(ct);
        await ListAdmin.EnsureAdministratorAsync(s, ct);
        var row = await ListAdmin.RefusalsAsync(() => s.Connection.QuerySingleAsync<(Guid, long)>(s.Command("""
            INSERT INTO mcm.organization (name, kind, phone, email, address, website, notes, retired)
            VALUES (@Name, @Kind, @Phone, @Email, @Address, @Website, @Notes, @Retired)
            RETURNING id, xmin::text::bigint
            """, organization, ct)), Duplicate);
        await s.CommitAsync(ct);
        return row;
    }

    public async Task<long> UpdateAsync(OrganizationData organization, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(organization);
        Check(organization);
        await using var s = await sessions.BeginAsync(ct);
        await ListAdmin.EnsureAdministratorAsync(s, ct);
        var version = await ListAdmin.RefusalsAsync(() => s.Connection.QuerySingleOrDefaultAsync<long?>(s.Command("""
            UPDATE mcm.organization
               SET name = @Name, kind = @Kind, phone = @Phone, email = @Email, address = @Address,
                   website = @Website, notes = @Notes, retired = @Retired
             WHERE id = @Id AND xmin::text::bigint = @Version
            RETURNING xmin::text::bigint
            """, organization, ct)), Duplicate);
        if (version is null)
        {
            var exists = await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                "SELECT EXISTS (SELECT 1 FROM mcm.organization WHERE id = @Id)", organization, ct));
            throw exists
                ? new ConcurrencyException("Someone else changed this organization after you opened it. Reload to see their change, then make yours again.")
                : new RecordNotFoundException("That organization doesn't exist.");
        }
        await s.CommitAsync(ct);
        return version.Value;
    }

    private static void Check(OrganizationData organization)
    {
        if (string.IsNullOrWhiteSpace(organization.Name))
            throw new ChangeRefusedException("An organization needs a name.");
        if (!OrganizationKinds.IsValid(organization.Kind))
            throw new ChangeRefusedException("Choose what kind of organization it is.");
    }

    private sealed class Row
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public string Kind { get; set; } = string.Empty;
        public string? Phone { get; set; }
        public string? Email { get; set; }
        public string? Address { get; set; }
        public string? Website { get; set; }
        public string? Notes { get; set; }
        public bool Retired { get; set; }
        public long Version { get; set; }

        public OrganizationData ToData() => new(Id, Name, Kind, Phone, Email, Address, Website, Notes, Retired, Version);
    }
}

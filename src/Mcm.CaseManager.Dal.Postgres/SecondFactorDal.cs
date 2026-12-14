using Dapper;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Dal.Postgres;

public sealed class SecondFactorDal(DbSessionFactory sessions) : ISecondFactorDal
{
    /// <summary>Wrong authenticator-app codes allowed per user per hour (SEC-1).</summary>
    public const int LockoutLimit = 5;

    private const string RecentFailuresSql = """
        SELECT count(*)::integer FROM mcm.second_factor_failure
         WHERE user_id = @userId AND at > now() - interval '1 hour'
        """;

    // --- Sign-in ---

    public async Task<bool> SkipForMcmTenantAsync(CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var value = await s.Connection.ExecuteScalarAsync<string?>(s.Command(
            "SELECT value FROM mcm.setting WHERE name = 'second_factor_skip_mcm_tenant'", null, ct));
        await s.CommitAsync(ct);
        // On only when stored as "true" (SEC-1); the migration stores it, so anything else is off.
        return string.Equals(value?.Trim(), "true", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<IReadOnlyList<CredentialData>> ListAsync(Guid userId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var rows = await s.Connection.QueryAsync<CredentialRow>(s.Command("""
            SELECT id AS "Id", kind AS "Kind", name AS "Name", credential_id AS "CredentialId",
                   created_at AS "CreatedAt", last_used AS "LastUsed"
              FROM mcm.user_credential WHERE user_id = @userId ORDER BY created_at, id
            """, new { userId }, ct));
        await s.CommitAsync(ct);
        return [.. rows.Select(r => new CredentialData(r.Id, r.Kind, r.Name, r.CredentialId, r.CreatedAt, r.LastUsed))];
    }

    public async Task<PasskeyData?> FindPasskeyAsync(byte[] credentialId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(credentialId);
        await using var s = await sessions.BeginAsync(ct);
        var row = await s.Connection.QuerySingleOrDefaultAsync<PasskeyRow>(s.Command("""
            SELECT id AS "Id", user_id AS "UserId", credential_id AS "CredentialId",
                   public_key AS "PublicKey", sign_count AS "SignCount"
              FROM mcm.user_credential WHERE kind = 'passkey' AND credential_id = @credentialId
            """, new { credentialId }, ct));
        await s.CommitAsync(ct);
        return row is null ? null : new PasskeyData(row.Id, row.UserId, row.CredentialId, row.PublicKey, row.SignCount);
    }

    public async Task<IReadOnlyList<AuthenticatorAppData>> ListAuthenticatorAppsAsync(Guid userId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var rows = await s.Connection.QueryAsync<AppRow>(s.Command("""
            SELECT id AS "Id", secret AS "Secret", last_step AS "LastStep"
              FROM mcm.user_credential WHERE user_id = @userId AND kind = 'authenticator_app'
             ORDER BY created_at, id
            """, new { userId }, ct));
        await s.CommitAsync(ct);
        return [.. rows.Select(r => new AuthenticatorAppData(r.Id, r.Secret, r.LastStep))];
    }

    public Task<bool> AddFirstPasskeyAsync(Guid userId, string name, byte[] credentialId, byte[] publicKey, long signCount, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(credentialId);
        ArgumentNullException.ThrowIfNull(publicKey);
        return AddFirstAsync(userId, CredentialKinds.Passkey, name, credentialId, publicKey, signCount, null, null, ct);
    }

    public Task<bool> AddFirstAuthenticatorAppAsync(Guid userId, string name, byte[] protectedSecret, long step, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(protectedSecret);
        return AddFirstAsync(userId, CredentialKinds.AuthenticatorApp, name, null, null, null, protectedSecret, step, ct);
    }

    private async Task<bool> AddFirstAsync(
        Guid userId, string kind, string name, byte[]? credentialId, byte[]? publicKey, long? signCount,
        byte[]? secret, long? step, CancellationToken ct)
    {
        var trimmed = name?.Trim();
        if (string.IsNullOrEmpty(trimmed))
            trimmed = CredentialKinds.DisplayName(kind);
        if (trimmed.Length > 100)
        {
            // Never cut between the two halves of a character outside the BMP (such as an emoji).
            var cut = char.IsHighSurrogate(trimmed[99]) ? 99 : 100;
            trimmed = trimmed[..cut];
        }

        await using var s = await sessions.BeginAsync(ct);
        // One registration at a time per user, so two at once can't both be "the first".
        await LockUserAsync(s, userId, ct);
        var added = await s.Connection.ExecuteAsync(s.Command("""
            INSERT INTO mcm.user_credential (user_id, kind, name, credential_id, public_key, sign_count, secret, last_step, last_used)
            SELECT @userId, @kind, @name, @credentialId, @publicKey, @signCount, @secret, @step, now()
             WHERE NOT EXISTS (SELECT 1 FROM mcm.user_credential WHERE user_id = @userId)
               AND EXISTS (SELECT 1 FROM mcm.app_user WHERE id = @userId AND status = 'active' AND second_factor_setup_open)
            """, new { userId, kind, name = trimmed, credentialId, publicKey, signCount, secret, step }, ct));
        if (added == 1)
            await CloseAsync(s, userId, ct);
        await s.CommitAsync(ct);
        return added == 1;
    }

    public async Task<bool> IsSetupOpenAsync(Guid userId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var open = await s.Connection.ExecuteScalarAsync<bool>(s.Command(
            "SELECT coalesce((SELECT second_factor_setup_open FROM mcm.app_user WHERE id = @userId), false)", new { userId }, ct));
        await s.CommitAsync(ct);
        return open;
    }

    public async Task CloseSetupAsync(Guid userId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        await CloseAsync(s, userId, ct);
        await s.CommitAsync(ct);
    }

    private static Task CloseAsync(DbSession s, Guid userId, CancellationToken ct)
        => s.Connection.ExecuteAsync(s.Command(
            "UPDATE mcm.app_user SET second_factor_setup_open = false WHERE id = @userId AND second_factor_setup_open", new { userId }, ct));

    public async Task RecordPasskeyUseAsync(Guid credentialId, long signCount, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        await s.Connection.ExecuteAsync(s.Command("""
            UPDATE mcm.user_credential SET sign_count = @signCount, last_used = now()
             WHERE id = @credentialId AND kind = 'passkey'
            """, new { credentialId, signCount }, ct));
        await s.CommitAsync(ct);
    }

    public async Task<CodeAttemptResult> TryCodeAsync(
        Guid userId, Func<IReadOnlyList<AuthenticatorAppData>, (Guid CredentialId, long Step)?> match, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(match);
        await using var s = await sessions.BeginAsync(ct);
        // One attempt at a time per user: the lockout check, the comparison and the count of a
        // wrong code happen together, so codes sent at once can't all slip under the limit.
        await LockUserAsync(s, userId, ct);
        if (await s.Connection.ExecuteScalarAsync<int>(s.Command(RecentFailuresSql, new { userId }, ct)) >= LockoutLimit)
        {
            await s.CommitAsync(ct);
            return CodeAttemptResult.RefusedWhileLocked;
        }
        var apps = (await s.Connection.QueryAsync<AppRow>(s.Command("""
            SELECT id AS "Id", secret AS "Secret", last_step AS "LastStep"
              FROM mcm.user_credential WHERE user_id = @userId AND kind = 'authenticator_app'
             ORDER BY created_at, id
            """, new { userId }, ct))).Select(r => new AuthenticatorAppData(r.Id, r.Secret, r.LastStep)).ToList();

        CodeAttemptResult result;
        if (match(apps) is { } found && apps.Any(a => a.Id == found.CredentialId))
        {
            // A code works once: that time step, or an earlier one, is refused afterwards.
            var updated = await s.Connection.ExecuteAsync(s.Command("""
                UPDATE mcm.user_credential SET last_step = @step, last_used = now()
                 WHERE id = @id AND user_id = @userId AND kind = 'authenticator_app'
                   AND (last_step IS NULL OR last_step < @step)
                """, new { id = found.CredentialId, userId, step = found.Step }, ct));
            result = updated == 1 ? CodeAttemptResult.Accepted : CodeAttemptResult.AlreadyUsed;
        }
        else
        {
            await s.Connection.ExecuteAsync(s.Command(
                "INSERT INTO mcm.second_factor_failure (user_id) VALUES (@userId)", new { userId }, ct));
            var count = await s.Connection.ExecuteScalarAsync<int>(s.Command(RecentFailuresSql, new { userId }, ct));
            if (count == LockoutLimit)
            {
                await s.Connection.ExecuteAsync(s.Command(
                    "SELECT mcm.raise_alert('administrator', 'second_factor_lockout', 'user', @userId)", new { userId }, ct));
            }
            result = count >= LockoutLimit ? CodeAttemptResult.LockedOut : CodeAttemptResult.Wrong;
        }
        await s.CommitAsync(ct);
        return result;
    }

    public async Task<int> RecentFailuresAsync(Guid userId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var count = await s.Connection.ExecuteScalarAsync<int>(s.Command(RecentFailuresSql, new { userId }, ct));
        await s.CommitAsync(ct);
        return count;
    }


    // --- Administrator ---

    public async Task ResetAsync(Guid userId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                "SELECT mcm.user_has_role(@userId, 'administrator')", new { userId = s.UserId }, ct)))
            throw new ChangeRefusedException("Only the Administrator can manage users and access.");
        await LockUserAsync(s, userId, ct);
        if (await s.Connection.ExecuteAsync(s.Command(
                "UPDATE mcm.app_user SET second_factor_setup_open = true WHERE id = @userId", new { userId }, ct)) != 1)
            throw new ChangeRefusedException("That user doesn't exist.");
        await s.Connection.ExecuteAsync(s.Command(
            "DELETE FROM mcm.user_credential WHERE user_id = @userId", new { userId }, ct));
        // A fresh start: earlier wrong codes don't lock out the new authenticator app.
        await s.Connection.ExecuteAsync(s.Command(
            "DELETE FROM mcm.second_factor_failure WHERE user_id = @userId", new { userId }, ct));
        // ADM-10: whoever signs in next as this user sets up the second step, so the Directors hear of it.
        await s.Connection.ExecuteAsync(s.Command(
            "SELECT mcm.raise_alert('director', 'second_factor_reset', 'user', @userId)", new { userId }, ct));
        await s.CommitAsync(ct);
    }

    private static Task LockUserAsync(DbSession s, Guid userId, CancellationToken ct)
        => s.Connection.ExecuteAsync(s.Command(
            "SELECT pg_advisory_xact_lock(hashtextextended('mcm.second_factor:' || @userId::text, 0))", new { userId }, ct));

    private sealed class CredentialRow
    {
        public Guid Id { get; set; }
        public string Kind { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public byte[]? CredentialId { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime? LastUsed { get; set; }
    }

    private sealed class PasskeyRow
    {
        public Guid Id { get; set; }
        public Guid UserId { get; set; }
        public byte[] CredentialId { get; set; } = [];
        public byte[] PublicKey { get; set; } = [];
        public long SignCount { get; set; }
    }

    private sealed class AppRow
    {
        public Guid Id { get; set; }
        public byte[] Secret { get; set; } = [];
        public long? LastStep { get; set; }
    }
}

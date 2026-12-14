using Dapper;
using Mcm.CaseManager.Dal;
using Npgsql;

namespace Mcm.CaseManager.Dal.Postgres;

public sealed class AccessDal(DbSessionFactory sessions) : IAccessDal
{
    /// <summary>Wrong access codes allowed per account per hour (ADM-6).</summary>
    public const int LockoutLimit = 5;

    public const int MaxCodeDays = 30;

    /// <summary>Roles and permissions an Administrator can assign (requirements section 1).</summary>
    private static readonly HashSet<string> AssignableRoles = new(StringComparer.Ordinal)
    {
        "director", "intake", "case_worker", "administrator", "reporter", "download", "export",
    };

    private const string RecentFailuresSql = """
        SELECT count(*) FROM mcm.access_code_failure
         WHERE provider = @provider AND subject = @subject AND at > now() - interval '1 hour'
        """;

    private const string HasLoginSql =
        "SELECT EXISTS (SELECT 1 FROM mcm.user_login WHERE provider = @provider AND subject = @subject)";

    // --- Sign-in ---

    public async Task<LoginMatch?> FindLoginAsync(ExternalAccount account, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(account);
        await using var s = await sessions.BeginAsync(ct);
        var row = await s.Connection.QuerySingleOrDefaultAsync<MatchRow>(s.Command("""
            UPDATE mcm.user_login l
               SET last_used = now(),
                   tenant_id = @tenant,
                   email = coalesce(@email, l.email),
                   name = coalesce(@name, l.name)
             WHERE l.provider = @provider AND l.subject = @subject
            RETURNING l.id AS "LoginId", l.user_id AS "UserId", (SELECT u.status = 'active' FROM mcm.app_user u WHERE u.id = l.user_id) AS "IsActive"
            """, new
        {
            provider = account.Provider,
            subject = account.Subject,
            tenant = account.TenantId,
            email = Trim(account.Email),
            name = Trim(account.Name),
        }, ct));
        await s.CommitAsync(ct);
        return row is null ? null : new LoginMatch(row.UserId, row.IsActive, row.LoginId);
    }

    public async Task<AccessRequestState> GetRequestStateAsync(string provider, string subject, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        if (await s.Connection.ExecuteScalarAsync<bool>(s.Command(HasLoginSql, new { provider, subject }, ct)))
        {
            await s.CommitAsync(ct);
            return AccessRequestState.HasAccess;
        }
        var failures = await s.Connection.ExecuteScalarAsync<long>(s.Command(RecentFailuresSql, new { provider, subject }, ct));
        var latest = await s.Connection.ExecuteScalarAsync<string?>(s.Command("""
            SELECT status FROM mcm.access_request
             WHERE provider = @provider AND subject = @subject
             ORDER BY requested_at DESC, id DESC
             LIMIT 1
            """, new { provider, subject }, ct));
        await s.CommitAsync(ct);
        return latest switch
        {
            "pending" => AccessRequestState.Pending,
            _ when failures >= LockoutLimit => AccessRequestState.LockedOut,
            "declined" => AccessRequestState.Declined,
            _ => AccessRequestState.None,
        };
    }

    public async Task<AccessRequestResult> SubmitRequestAsync(
        ExternalAccount account, string nameEntered, byte[] codeHash, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(account);
        ArgumentNullException.ThrowIfNull(codeHash);
        var name = Trim(nameEntered) ?? throw new ChangeRefusedException("Enter your name.");
        if (name.Length > 200)
            throw new ChangeRefusedException("The name is too long.");

        await using var s = await sessions.BeginAsync(ct);
        var key = new { provider = account.Provider, subject = account.Subject };
        // One attempt at a time per account, so the lockout count can't be raced.
        await s.Connection.ExecuteAsync(s.Command(
            "SELECT pg_advisory_xact_lock(hashtextextended(@provider || ':' || @subject, 0))", key, ct));

        if (await s.Connection.ExecuteScalarAsync<bool>(s.Command(HasLoginSql, key, ct)))
        {
            await s.CommitAsync(ct);
            return AccessRequestResult.HasAccess;
        }
        if (await s.Connection.ExecuteScalarAsync<long>(s.Command(RecentFailuresSql, key, ct)) >= LockoutLimit)
        {
            await s.CommitAsync(ct);
            return AccessRequestResult.LockedOut;
        }
        if (await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                "SELECT EXISTS (SELECT 1 FROM mcm.access_request WHERE provider = @provider AND subject = @subject AND status = 'pending')",
                key, ct)))
        {
            await s.CommitAsync(ct);
            return AccessRequestResult.AlreadyPending;
        }

        var used = await s.Connection.QuerySingleOrDefaultAsync<UsedCodeRow>(s.Command("""
            UPDATE mcm.access_code SET used_at = now()
             WHERE code_hash = @codeHash AND used_at IS NULL AND revoked_at IS NULL AND expires_at > now()
            RETURNING id AS "Id", first_administrator AS "FirstAdministrator"
            """, new { codeHash }, ct));
        var codeId = used?.Id;
        if (codeId is null)
        {
            await s.Connection.ExecuteAsync(s.Command(
                "INSERT INTO mcm.access_code_failure (provider, subject) VALUES (@provider, @subject)", key, ct));
            var failures = await s.Connection.ExecuteScalarAsync<long>(s.Command(RecentFailuresSql, key, ct));
            if (failures == LockoutLimit)
            {
                // Content-free: the Administrators see that an account was locked out, nothing more.
                await s.Connection.ExecuteAsync(s.Command(
                    "SELECT mcm.raise_alert('administrator', 'access_lockout', NULL, NULL)", null, ct));
            }
            await s.CommitAsync(ct);
            return failures >= LockoutLimit ? AccessRequestResult.LockedOut : AccessRequestResult.WrongCode;
        }

        var requestId = await s.Connection.ExecuteScalarAsync<Guid>(s.Command("""
            INSERT INTO mcm.access_request
                (provider, subject, tenant_id, reported_email, reported_name, name_entered, access_code_id)
            VALUES (@provider, @subject, @tenant, @email, @reportedName, @name, @codeId)
            RETURNING id
            """, new
        {
            provider = account.Provider,
            subject = account.Subject,
            tenant = account.TenantId,
            email = Trim(account.Email),
            reportedName = Trim(account.Name),
            name,
            codeId,
        }, ct));

        if (used!.FirstAdministrator)
        {
            // One first Administrator, ever: serialized, and only while there is none.
            await s.Connection.ExecuteAsync(s.Command("SELECT pg_advisory_xact_lock(hashtextextended('mcm.first_administrator', 0))", null, ct));
            if (!await AnyAdministratorAsync(s, ct))
            {
                var userId = await s.Connection.ExecuteScalarAsync<Guid>(s.Command(
                    "INSERT INTO mcm.app_user (display_name, notice_email) VALUES (@name, @email) RETURNING id",
                    new { name, email = Trim(account.Email) }, ct));
                await s.Connection.ExecuteAsync(s.Command(
                    "INSERT INTO mcm.app_user_role (user_id, role) VALUES (@userId, 'administrator')", new { userId }, ct));
                await s.Connection.ExecuteAsync(s.Command("""
                    INSERT INTO mcm.user_login (user_id, provider, subject, tenant_id, email, name)
                    VALUES (@userId, @provider, @subject, @tenant, @email, @reportedName)
                    """, new
                {
                    userId, provider = account.Provider, subject = account.Subject, tenant = account.TenantId,
                    email = Trim(account.Email), reportedName = Trim(account.Name),
                }, ct));
                await s.Connection.ExecuteAsync(s.Command("""
                    UPDATE mcm.access_request SET status = 'approved', decided_at = now(), user_id = @userId WHERE id = @requestId
                    """, new { userId, requestId }, ct));
                await RaiseAccessChangeAsync(s, userId, ct);
                await s.CommitAsync(ct);
                return AccessRequestResult.ApprovedAsFirstAdministrator;
            }
        }
        await s.CommitAsync(ct);
        return AccessRequestResult.Submitted;
    }

    public async Task<DateTime> CreateFirstAdministratorCodeAsync(string madeFor, byte[] codeHash, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(codeHash);
        var name = Trim(madeFor) ?? throw new ChangeRefusedException("Say who the code is for.");
        await using var s = await sessions.BeginAsync(ct);
        if (await AnyAdministratorAsync(s, ct))
            throw new ChangeRefusedException("There is already an Administrator: they make access codes in the app.");
        var expires = await s.Connection.ExecuteScalarAsync<DateTime>(s.Command("""
            INSERT INTO mcm.access_code (code_hash, made_for, first_administrator, expires_at)
            VALUES (@codeHash, @name, true, now() + interval '1 day')
            RETURNING expires_at
            """, new { codeHash, name }, ct));
        await s.CommitAsync(ct);
        return expires;
    }

    private static Task<bool> AnyAdministratorAsync(DbSession s, CancellationToken ct)
        => s.Connection.ExecuteScalarAsync<bool>(s.Command("""
            SELECT EXISTS (SELECT 1 FROM mcm.app_user u JOIN mcm.app_user_role r ON r.user_id = u.id
                            WHERE u.status = 'active' AND r.role = 'administrator')
            """, null, ct));

    // --- Access codes ---

    public async Task<IReadOnlyList<AccessCodeData>> ListCodesAsync(CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        await EnsureAdministratorAsync(s, ct);
        var rows = await s.Connection.QueryAsync<CodeRow>(s.Command(CodeSql + """
             WHERE c.used_at IS NULL AND c.revoked_at IS NULL AND c.expires_at > now()
                OR c.created_at > now() - interval '90 days'
             ORDER BY c.created_at DESC
            """, null, ct));
        await s.CommitAsync(ct);
        return [.. rows.Select(r => r.ToData())];
    }

    public async Task<AccessCodeData> CreateCodeAsync(string madeFor, byte[] codeHash, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(codeHash);
        var name = Trim(madeFor) ?? throw new ChangeRefusedException("Enter who the code is for.");
        if (name.Length > 200)
            throw new ChangeRefusedException("The name is too long.");
        await using var s = await sessions.BeginAsync(ct);
        await EnsureAdministratorAsync(s, ct);
        var id = await s.Connection.ExecuteScalarAsync<Guid>(s.Command("""
            INSERT INTO mcm.access_code (code_hash, made_for, expires_at)
            VALUES (@codeHash, @name,
                    now() + make_interval(days => least(greatest(coalesce(
                        (SELECT CASE WHEN value ~ '^[0-9]{1,3}$' THEN value::integer END
                           FROM mcm.setting WHERE name = 'access_code_days'), 7), 1), @maxDays)))
            RETURNING id
            """, new { codeHash, name, maxDays = MaxCodeDays }, ct));
        var row = await s.Connection.QuerySingleAsync<CodeRow>(s.Command(CodeSql + " WHERE c.id = @id", new { id }, ct));
        await s.CommitAsync(ct);
        return row.ToData();
    }

    public async Task RevokeCodeAsync(Guid codeId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        await EnsureAdministratorAsync(s, ct);
        var changed = await s.Connection.ExecuteAsync(s.Command(
            "UPDATE mcm.access_code SET revoked_at = now() WHERE id = @codeId AND used_at IS NULL AND revoked_at IS NULL",
            new { codeId }, ct));
        if (changed == 0)
            throw new ChangeRefusedException("That code was already used or withdrawn.");
        await s.CommitAsync(ct);
    }

    private const string CodeSql = """
        SELECT c.id AS "Id", c.made_for AS "MadeFor", c.created_at AS "CreatedAt",
               cu.display_name AS "CreatedBy", c.expires_at AS "ExpiresAt",
               c.used_at AS "UsedAt", c.revoked_at AS "RevokedAt"
          FROM mcm.access_code c
          LEFT JOIN mcm.app_user cu ON cu.id = c.created_by
        """;

    // --- Requests ---

    public async Task<IReadOnlyList<AccessRequestData>> ListRequestsAsync(CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        await EnsureAdministratorAsync(s, ct);
        var rows = await s.Connection.QueryAsync<RequestRow>(s.Command("""
            SELECT r.id AS "Id", r.provider AS "Provider", r.tenant_id AS "TenantId",
                   r.reported_email AS "ReportedEmail", r.reported_name AS "ReportedName",
                   r.name_entered AS "NameEntered", c.made_for AS "CodeMadeFor",
                   r.requested_at AS "RequestedAt", r.status AS "Status",
                   du.display_name AS "DecidedBy", r.decided_at AS "DecidedAt",
                   r.user_id AS "UserId", ru.display_name AS "UserName"
              FROM mcm.access_request r
              JOIN mcm.access_code c ON c.id = r.access_code_id
              LEFT JOIN mcm.app_user du ON du.id = r.decided_by
              LEFT JOIN mcm.app_user ru ON ru.id = r.user_id
             WHERE r.status = 'pending' OR r.decided_at > now() - interval '90 days'
             ORDER BY r.status <> 'pending', r.requested_at DESC
            """, null, ct));
        await s.CommitAsync(ct);
        return [.. rows.Select(r => r.ToData())];
    }

    public async Task<Guid> ApproveRequestAsync(AccessApproval approval, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(approval);
        await using var s = await sessions.BeginAsync(ct);
        await EnsureAdministratorAsync(s, ct);
        var request = await s.Connection.QuerySingleOrDefaultAsync<PendingRow>(s.Command("""
            SELECT provider AS "Provider", subject AS "Subject", tenant_id AS "TenantId",
                   reported_email AS "ReportedEmail", reported_name AS "ReportedName"
              FROM mcm.access_request
             WHERE id = @id AND status = 'pending'
               FOR UPDATE
            """, new { id = approval.RequestId }, ct))
            ?? throw new ChangeRefusedException("That request was already decided.");

        Guid userId;
        if (approval.ExistingUserId is { } existing)
        {
            if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                    "SELECT EXISTS (SELECT 1 FROM mcm.app_user WHERE id = @existing)", new { existing }, ct)))
                throw new ChangeRefusedException("That user no longer exists.");
            userId = existing;
        }
        else
        {
            var displayName = Trim(approval.DisplayName) ?? throw new ChangeRefusedException("Enter the user's name.");
            var roles = CheckRoles(approval.Roles);
            await EnsurePersonFreeAsync(s, approval.PersonId, null, ct);
            userId = await s.Connection.ExecuteScalarAsync<Guid>(s.Command("""
                INSERT INTO mcm.app_user (display_name, notice_email, person_id)
                VALUES (@displayName, @noticeEmail, @personId)
                RETURNING id
                """, new { displayName, noticeEmail = Trim(approval.NoticeEmail), personId = approval.PersonId }, ct));
            foreach (var role in roles)
            {
                await s.Connection.ExecuteAsync(s.Command(
                    "INSERT INTO mcm.app_user_role (user_id, role) VALUES (@userId, @role)", new { userId, role }, ct));
            }
        }

        try
        {
            await s.Connection.ExecuteAsync(s.Command("""
                INSERT INTO mcm.user_login (user_id, provider, subject, tenant_id, email, name)
                VALUES (@userId, @Provider, @Subject, @TenantId, @ReportedEmail, @ReportedName)
                """, new { userId, request.Provider, request.Subject, request.TenantId, request.ReportedEmail, request.ReportedName }, ct));
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw new ChangeRefusedException("That account already belongs to a user.");
        }

        await s.Connection.ExecuteAsync(s.Command("""
            UPDATE mcm.access_request
               SET status = 'approved', decided_by = @me, decided_at = now(), user_id = @userId
             WHERE id = @id
            """, new { id = approval.RequestId, me = s.UserId, userId }, ct));
        await RaiseAccessChangeAsync(s, userId, ct);
        await s.CommitAsync(ct);
        return userId;
    }

    public async Task DeclineRequestAsync(Guid requestId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        await EnsureAdministratorAsync(s, ct);
        var changed = await s.Connection.ExecuteAsync(s.Command("""
            UPDATE mcm.access_request SET status = 'declined', decided_by = @me, decided_at = now()
             WHERE id = @requestId AND status = 'pending'
            """, new { requestId, me = s.UserId }, ct));
        if (changed == 0)
            throw new ChangeRefusedException("That request was already decided.");
        await s.CommitAsync(ct);
    }

    // --- Users ---

    public async Task<IReadOnlyList<UserSummaryData>> ListUsersAsync(CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        await EnsureAdministratorAsync(s, ct);
        var rows = await s.Connection.QueryAsync<UserSummaryRow>(s.Command("""
            SELECT u.id AS "Id", u.display_name AS "DisplayName", u.status = 'active' AS "IsActive",
                   u.last_sign_in AS "LastSignIn",
                   coalesce((SELECT array_agg(r.role ORDER BY r.role) FROM mcm.app_user_role r WHERE r.user_id = u.id), '{}') AS "Roles",
                   (SELECT count(*)::integer FROM mcm.user_login l WHERE l.user_id = u.id) AS "Accounts"
              FROM mcm.app_user u
             ORDER BY u.status <> 'active', u.display_name
            """, null, ct));
        await s.CommitAsync(ct);
        return [.. rows.Select(r => new UserSummaryData(r.Id, r.DisplayName, r.IsActive, r.LastSignIn, r.Roles, r.Accounts))];
    }

    public async Task<UserDetailData> GetUserAsync(Guid userId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        await EnsureAdministratorAsync(s, ct);
        var user = await s.Connection.QuerySingleOrDefaultAsync<UserDetailRow>(s.Command("""
            SELECT u.id AS "Id", u.display_name AS "DisplayName", u.notice_email AS "NoticeEmail",
                   u.person_id AS "PersonId",
                   concat_ws(' ', nullif(p.given_name, ''), nullif(p.family_name, '')) AS "PersonName",
                   u.status = 'active' AS "IsActive", u.last_sign_in AS "LastSignIn",
                   u.second_factor_setup_open AS "SecondFactorSetupOpen",
                   coalesce((SELECT array_agg(r.role ORDER BY r.role) FROM mcm.app_user_role r WHERE r.user_id = u.id), '{}') AS "Roles"
              FROM mcm.app_user u
              LEFT JOIN mcm.person p ON p.id = u.person_id
             WHERE u.id = @userId
            """, new { userId }, ct))
            ?? throw new ChangeRefusedException("That user doesn't exist.");
        var logins = await s.Connection.QueryAsync<LoginRow>(s.Command("""
            SELECT id AS "Id", provider AS "Provider", email AS "Email", name AS "Name",
                   created_at AS "AddedAt", last_used AS "LastUsed"
              FROM mcm.user_login WHERE user_id = @userId ORDER BY created_at
            """, new { userId }, ct));
        // SEC-1: the user's passkeys and authenticator apps, by name only (never a key or secret).
        var credentials = await s.Connection.QueryAsync<CredentialRow>(s.Command("""
            SELECT id AS "Id", kind AS "Kind", name AS "Name", created_at AS "CreatedAt", last_used AS "LastUsed"
              FROM mcm.user_credential WHERE user_id = @userId ORDER BY created_at, id
            """, new { userId }, ct));
        await s.CommitAsync(ct);
        return new UserDetailData(user.Id, user.DisplayName, user.NoticeEmail, user.PersonId,
            string.IsNullOrEmpty(user.PersonName) ? null : user.PersonName, user.IsActive, user.LastSignIn, user.Roles,
            [.. logins.Select(l => new UserLoginData(l.Id, l.Provider, l.Email, l.Name, l.AddedAt, l.LastUsed))],
            [.. credentials.Select(c => new CredentialData(c.Id, c.Kind, c.Name, null, c.CreatedAt, c.LastUsed))],
            user.SecondFactorSetupOpen);
    }

    public async Task UpdateUserAsync(UserUpdateData update, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        var displayName = Trim(update.DisplayName) ?? throw new ChangeRefusedException("Enter the user's name.");
        var roles = CheckRoles(update.Roles);

        await using var s = await sessions.BeginAsync(ct);
        await EnsureAdministratorAsync(s, ct);
        var current = await s.Connection.QuerySingleOrDefaultAsync<CurrentRow>(s.Command("""
            SELECT u.status = 'active' AS "IsActive",
                   coalesce((SELECT array_agg(r.role) FROM mcm.app_user_role r WHERE r.user_id = u.id), '{}') AS "Roles"
              FROM mcm.app_user u WHERE u.id = @Id
               FOR UPDATE
            """, new { update.Id }, ct))
            ?? throw new ChangeRefusedException("That user doesn't exist.");

        if (update.Id == s.UserId)
        {
            if (!update.IsActive)
                throw new ChangeRefusedException("You can't disable your own user.");
            if (!roles.Contains("administrator"))
                throw new ChangeRefusedException("You can't remove your own Administrator role; another Administrator can.");
        }
        await EnsurePersonFreeAsync(s, update.PersonId, update.Id, ct);

        // Only changed values are written, so the change log shows what actually changed.
        await s.Connection.ExecuteAsync(s.Command("""
            UPDATE mcm.app_user
               SET display_name = @displayName, notice_email = @noticeEmail, person_id = @PersonId,
                   status = CASE WHEN @IsActive THEN 'active' ELSE 'disabled' END
             WHERE id = @Id
               AND (display_name, notice_email, person_id, status)
                   IS DISTINCT FROM (@displayName, @noticeEmail, @PersonId, CASE WHEN @IsActive THEN 'active' ELSE 'disabled' END)
            """, new { update.Id, displayName, noticeEmail = Trim(update.NoticeEmail), update.PersonId, update.IsActive }, ct));

        var before = current.Roles.ToHashSet(StringComparer.Ordinal);
        foreach (var role in before.Except(roles))
        {
            await s.Connection.ExecuteAsync(s.Command(
                "DELETE FROM mcm.app_user_role WHERE user_id = @Id AND role = @role", new { update.Id, role }, ct));
        }
        foreach (var role in roles.Except(before))
        {
            await s.Connection.ExecuteAsync(s.Command(
                "INSERT INTO mcm.app_user_role (user_id, role) VALUES (@Id, @role)", new { update.Id, role }, ct));
        }

        var removed = 0;
        if (update.RemovedLoginIds.Count > 0)
        {
            removed = await s.Connection.ExecuteAsync(s.Command(
                "DELETE FROM mcm.user_login WHERE user_id = @Id AND id = ANY(@ids)",
                new { update.Id, ids = update.RemovedLoginIds.ToArray() }, ct));
            if (update.Id == s.UserId && !await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                    "SELECT EXISTS (SELECT 1 FROM mcm.user_login WHERE user_id = @Id)", new { update.Id }, ct)))
                throw new ChangeRefusedException("You can't remove your own last sign-in account; you couldn't sign in again.");
        }

        if (!before.SetEquals(roles) || current.IsActive != update.IsActive || removed > 0)
            await RaiseAccessChangeAsync(s, update.Id, ct);
        await s.CommitAsync(ct);
    }

    public async Task<IReadOnlyList<LookupData>> ListUnlinkedPeopleAsync(Guid? keepPersonId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        await EnsureAdministratorAsync(s, ct);
        var rows = await s.Connection.QueryAsync<LookupData>(s.Command("""
            SELECT p.id AS "Id",
                   concat_ws(' ', nullif(p.given_name, ''), nullif(p.family_name, '')) AS "Name",
                   NULL::text AS "Code"
              FROM mcm.person p
             WHERE p.merged_into IS NULL
               AND (p.id = @keepPersonId
                    OR (mcm.is_team_person(p.id)
                        AND NOT EXISTS (SELECT 1 FROM mcm.app_user u WHERE u.person_id = p.id)))
             ORDER BY p.family_name, p.given_name
            """, new { keepPersonId }, ct));
        await s.CommitAsync(ct);
        return [.. rows];
    }

    // --- Alerts ---

    public async Task<IReadOnlyList<AlertData>> ListAlertsAsync(CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var rows = await s.Connection.QueryAsync<AlertRow>(s.Command("""
            SELECT a.id AS "Id", a.kind AS "Kind", a.record_type AS "RecordType", a.record_id AS "RecordId",
                   CASE WHEN a.record_type = 'user' THEN (SELECT u.display_name FROM mcm.app_user u WHERE u.id = a.record_id)
                        -- A case's number only while the user may see the case.
                        WHEN a.record_type = 'case' AND mcm.can_see_case(@me, a.record_id)
                        THEN (SELECT c.number FROM mcm.case_file c WHERE c.id = a.record_id)
                        -- A tip's number only while the user may see it (HOME-4).
                        WHEN a.record_type = 'inquiry' AND mcm.can_see_inquiry(@me, a.record_id)
                        THEN (SELECT i.number FROM mcm.inquiry i WHERE i.id = a.record_id)
                        -- A person's name only while the user may see the person.
                        WHEN a.record_type = 'person' AND mcm.can_see_person(@me, a.record_id)
                        THEN (SELECT coalesce(nullif(concat_ws(' ', nullif(p.given_name, ''), nullif(p.family_name, '')), ''), '(no name)')
                                FROM mcm.person p WHERE p.id = a.record_id)
                        -- PEP-5: the person, where they turned up, and their other cases, while the
                        -- user may see the file.
                        WHEN a.record_type = 'pep_link'
                        THEN (SELECT concat(coalesce(nullif(concat_ws(' ', nullif(p.given_name, ''), nullif(p.family_name, '')), ''), '(no name)'), ': ',
                                            coalesce('case ' || c.number,
                                                     -- An inquiry's number only to whoever may see it.
                                                     CASE WHEN mcm.user_has_role(@me, 'director') OR mcm.can_see_inquiry(@me, i.id)
                                                          THEN 'inquiry ' || i.number ELSE 'an inquiry' END),
                                            (SELECT '; their other cases: ' || string_agg(DISTINCT oc.number, ', ')
                                               FROM mcm.person_links(l.person_id) ol
                                               JOIN mcm.case_file oc ON oc.id = ol.case_id
                                              WHERE ol.case_id IS DISTINCT FROM l.case_id
                                                AND (NOT ol.protected OR mcm.user_has_role(@me, 'director'))))
                                FROM mcm.pep_link l
                                JOIN mcm.person p ON p.id = l.person_id
                                LEFT JOIN mcm.case_file c ON c.id = l.case_id
                                LEFT JOIN mcm.inquiry i ON i.id = l.inquiry_id
                               WHERE l.id = a.record_id AND mcm.can_see_pep_file(@me, l.person_id)
                                 -- TIP-2: a link only a protected source makes is named to the Directors alone.
                                 AND (mcm.user_has_role(@me, 'director')
                                      OR (NOT l.protected
                                          AND EXISTS (SELECT 1 FROM mcm.person_links(l.person_id) pl
                                                       WHERE NOT pl.protected
                                                         AND (pl.inquiry_id = l.inquiry_id OR pl.case_id = l.case_id))))) END AS "RecordLabel",
                   CASE WHEN a.record_type = 'person' THEN a.record_id
                        WHEN a.record_type = 'pep_link' THEN (SELECT l.person_id FROM mcm.pep_link l WHERE l.id = a.record_id) END AS "PersonId",
                   -- The cases a PEP alert names that the user can't open: logged as case lookups.
                   CASE WHEN a.record_type = 'pep_link' THEN
                        ARRAY(SELECT DISTINCT x.case_id
                                FROM mcm.pep_link l
                                CROSS JOIN LATERAL (SELECT l.case_id
                                                    UNION
                                                    SELECT ol.case_id FROM mcm.person_links(l.person_id) ol
                                                     WHERE NOT ol.protected OR mcm.user_has_role(@me, 'director')) x
                               WHERE l.id = a.record_id AND x.case_id IS NOT NULL
                                 AND mcm.can_see_pep_file(@me, l.person_id)
                                 AND NOT mcm.can_see_case(@me, x.case_id)) END AS "LookedUpCaseIds",
                   a.raised_at AS "RaisedAt", a.read_at AS "ReadAt"
              FROM mcm.alert a
             WHERE a.user_id = @me
               AND (a.read_at IS NULL OR a.raised_at > now() - interval '30 days')
             ORDER BY a.read_at IS NOT NULL, a.raised_at DESC
             LIMIT 50
            """, new { me = s.UserId }, ct));
        await s.CommitAsync(ct);
        return [.. rows.Select(r => new AlertData(r.Id, r.Kind, r.RecordType, r.RecordId, r.RecordLabel, r.RaisedAt, r.ReadAt, r.PersonId,
            r.LookedUpCaseIds ?? []))];
    }

    public async Task MarkAlertReadAsync(Guid alertId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        await s.Connection.ExecuteAsync(s.Command(
            "UPDATE mcm.alert SET read_at = now() WHERE id = @alertId AND user_id = @me AND read_at IS NULL",
            new { alertId, me = s.UserId }, ct));
        await s.CommitAsync(ct);
    }

    // --- Helpers ---

    private static async Task EnsureAdministratorAsync(DbSession s, CancellationToken ct)
    {
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                "SELECT mcm.user_has_role(@userId, 'administrator')", new { userId = s.UserId }, ct)))
            throw new ChangeRefusedException("Only the Administrator can manage users and access.");
    }

    private static async Task EnsurePersonFreeAsync(DbSession s, Guid? personId, Guid? userId, CancellationToken ct)
    {
        if (personId is null)
            return;
        var other = await s.Connection.ExecuteScalarAsync<bool>(s.Command(
            "SELECT EXISTS (SELECT 1 FROM mcm.app_user WHERE person_id = @personId AND id IS DISTINCT FROM @userId)",
            new { personId, userId }, ct));
        if (other)
            throw new ChangeRefusedException("That person record already belongs to another user.");
        var exists = await s.Connection.ExecuteScalarAsync<bool>(s.Command(
            "SELECT EXISTS (SELECT 1 FROM mcm.person WHERE id = @personId AND merged_into IS NULL)", new { personId }, ct));
        if (!exists)
            throw new ChangeRefusedException("That person record no longer exists.");
    }

    /// <summary>ADM-10: every access change alerts the Directors, including a change by an Administrator to themselves.</summary>
    private static Task RaiseAccessChangeAsync(DbSession s, Guid userId, CancellationToken ct)
        => s.Connection.ExecuteAsync(s.Command(
            "SELECT mcm.raise_alert('director', 'access_change', 'user', @userId)", new { userId }, ct));

    private static HashSet<string> CheckRoles(IReadOnlyList<string> roles)
    {
        var set = new HashSet<string>(roles ?? [], StringComparer.Ordinal);
        if (set.Any(r => !AssignableRoles.Contains(r)))
            throw new ChangeRefusedException("Unknown role or permission.");
        return set;
    }

    private static string? Trim(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private sealed class UsedCodeRow
    {
        public Guid Id { get; set; }
        public bool FirstAdministrator { get; set; }
    }

    private sealed class MatchRow
    {
        public Guid LoginId { get; set; }
        public Guid UserId { get; set; }
        public bool IsActive { get; set; }
    }

    private sealed class CurrentRow
    {
        public bool IsActive { get; set; }
        public string[] Roles { get; set; } = [];
    }

    private sealed class CodeRow
    {
        public Guid Id { get; set; }
        public string MadeFor { get; set; } = string.Empty;
        public DateTime CreatedAt { get; set; }
        public string? CreatedBy { get; set; }
        public DateTime ExpiresAt { get; set; }
        public DateTime? UsedAt { get; set; }
        public DateTime? RevokedAt { get; set; }

        public AccessCodeData ToData() => new(Id, MadeFor, CreatedAt, CreatedBy, ExpiresAt, UsedAt, RevokedAt);
    }

    private sealed class RequestRow
    {
        public Guid Id { get; set; }
        public string Provider { get; set; } = string.Empty;
        public string? TenantId { get; set; }
        public string? ReportedEmail { get; set; }
        public string? ReportedName { get; set; }
        public string NameEntered { get; set; } = string.Empty;
        public string CodeMadeFor { get; set; } = string.Empty;
        public DateTime RequestedAt { get; set; }
        public string Status { get; set; } = string.Empty;
        public string? DecidedBy { get; set; }
        public DateTime? DecidedAt { get; set; }
        public Guid? UserId { get; set; }
        public string? UserName { get; set; }

        public AccessRequestData ToData() => new(Id, Provider, TenantId, ReportedEmail, ReportedName, NameEntered,
            CodeMadeFor, RequestedAt, Status, DecidedBy, DecidedAt, UserId, UserName);
    }

    private sealed class PendingRow
    {
        public string Provider { get; set; } = string.Empty;
        public string Subject { get; set; } = string.Empty;
        public string? TenantId { get; set; }
        public string? ReportedEmail { get; set; }
        public string? ReportedName { get; set; }
    }

    private sealed class UserSummaryRow
    {
        public Guid Id { get; set; }
        public string DisplayName { get; set; } = string.Empty;
        public bool IsActive { get; set; }
        public DateTime? LastSignIn { get; set; }
        public string[] Roles { get; set; } = [];
        public int Accounts { get; set; }
    }

    private sealed class UserDetailRow
    {
        public Guid Id { get; set; }
        public string DisplayName { get; set; } = string.Empty;
        public string? NoticeEmail { get; set; }
        public Guid? PersonId { get; set; }
        public string? PersonName { get; set; }
        public bool IsActive { get; set; }
        public DateTime? LastSignIn { get; set; }
        public bool SecondFactorSetupOpen { get; set; }
        public string[] Roles { get; set; } = [];
    }

    private sealed class CredentialRow
    {
        public Guid Id { get; set; }
        public string Kind { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public DateTime CreatedAt { get; set; }
        public DateTime? LastUsed { get; set; }
    }

    private sealed class LoginRow
    {
        public Guid Id { get; set; }
        public string Provider { get; set; } = string.Empty;
        public string? Email { get; set; }
        public string? Name { get; set; }
        public DateTime AddedAt { get; set; }
        public DateTime? LastUsed { get; set; }
    }

    private sealed class AlertRow
    {
        public Guid Id { get; set; }
        public string Kind { get; set; } = string.Empty;
        public string? RecordType { get; set; }
        public Guid? RecordId { get; set; }
        public string? RecordLabel { get; set; }
        public DateTime RaisedAt { get; set; }
        public DateTime? ReadAt { get; set; }
        public Guid? PersonId { get; set; }
        public Guid[]? LookedUpCaseIds { get; set; }
    }
}

using Dapper;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Dal.Postgres;

/// <summary>The CASE-28 check, and the take-down tasks of CASE-30, shared by the data classes.</summary>
internal static class ConsentChecks
{
    /// <summary>
    /// Whether a current signed consent form on the case covers the service. The covering forms
    /// and their service rows are held (FOR SHARE) until the transaction ends, so a withdrawal or
    /// an edit that unticks the service waits for it; one that commits first is seen, since the
    /// locked rows are checked again (a removed service row drops out).
    /// </summary>
    public static async Task<bool> CoveredAsync(DbSession s, Guid caseId, Guid serviceId, CancellationToken ct)
        => (await s.Connection.QueryAsync<Guid>(s.Command("""
            SELECT k.id FROM mcm.consent k
              JOIN mcm.consent_covered_service x ON x.consent_id = k.id AND x.service_id = @serviceId
             WHERE k.case_id = @caseId AND k.withdrawn_at IS NULL AND mcm.consent_is_current(k.id)
               FOR SHARE OF k, x
            """, new { caseId, serviceId }, ct))).Any();

    /// <summary>The services current forms on the case cover now.</summary>
    public static async Task<HashSet<Guid>> CoveredServicesAsync(DbSession s, Guid caseId, CancellationToken ct)
        => [.. await s.Connection.QueryAsync<Guid>(s.Command("""
            SELECT DISTINCT x.service_id FROM mcm.consent k
              JOIN mcm.consent_covered_service x ON x.consent_id = k.id
             WHERE k.case_id = @caseId AND mcm.consent_is_current(k.id)
            """, new { caseId }, ct))];

    /// <summary>What current forms cover on each case where <paramref name="personId"/> is a subject with a form.</summary>
    public static async Task<Dictionary<Guid, HashSet<Guid>>> CoveredForSubjectAsync(DbSession s, Guid personId, CancellationToken ct)
    {
        var cases = await s.Connection.QueryAsync<Guid>(s.Command(
            "SELECT DISTINCT case_id FROM mcm.consent WHERE subject_person_id = @personId AND withdrawn_at IS NULL", new { personId }, ct));
        var result = new Dictionary<Guid, HashSet<Guid>>();
        foreach (var caseId in cases)
            result[caseId] = await CoveredServicesAsync(s, caseId, ct);
        return result;
    }

    /// <summary>The note on take-down tasks made because a form was changed.</summary>
    public const string FormChanged = "The consent form was changed and no longer covers this (CASE-30).";

    /// <summary>
    /// The services the form names that have something still running on the case: publicity that
    /// hasn't ended, or activities recorded since the service was last stopped.
    /// </summary>
    public static async Task<IReadOnlyList<Guid>> RunningUnderAsync(DbSession s, Guid caseId, Guid consentId, CancellationToken ct)
        => [.. await s.Connection.QueryAsync<Guid>(s.Command("""
            SELECT x.service_id FROM mcm.consent_covered_service x
             WHERE x.consent_id = @consentId
               AND (EXISTS (SELECT 1 FROM mcm.publicity p JOIN mcm.publicity_type pt ON pt.id = p.type_id
                             WHERE p.case_id = @caseId AND p.ended_on IS NULL AND pt.consent_service_id = x.service_id)
                    OR EXISTS (SELECT 1 FROM mcm.activity a JOIN mcm.activity_type at ON at.id = a.type_id
                                WHERE a.case_id = @caseId AND at.consent_service_id = x.service_id
                                  AND NOT EXISTS (SELECT 1 FROM mcm.task t
                                                   WHERE t.case_id = @caseId AND t.stop_service_id = x.service_id
                                                     AND t.status <> 'cancelled' AND t.created_at >= a.created_at)))
            """, new { consentId, caseId }, ct))];

    /// <summary>
    /// Cancels the open tasks made only because a form was changed (a corrected detail clears its
    /// check), once a checked form covers their service again. Tasks from a withdrawal or a
    /// closing stay.
    /// </summary>
    public static async Task CancelRestoredAsync(DbSession s, Guid caseId, CancellationToken ct)
    {
        var covered = await CoveredServicesAsync(s, caseId, ct);
        await s.Connection.ExecuteAsync(s.Command("""
            UPDATE mcm.task t
               SET status = 'cancelled', completed_at = now(), completed_by = @userId,
                   completion_note = 'The consent form was checked again and covers this.'
             WHERE t.case_id = @caseId AND t.status = 'open' AND t.notes = @why
               AND (t.stop_service_id = ANY(@covered)
                    OR EXISTS (SELECT 1 FROM mcm.publicity p JOIN mcm.publicity_type pt ON pt.id = p.type_id
                                WHERE p.id = t.publicity_id AND pt.consent_service_id = ANY(@covered)))
            """, new { caseId, userId = s.UserId, why = FormChanged, covered = covered.ToArray() }, ct));
    }

    /// <summary>Take-down tasks for what was covered <paramref name="before"/> and isn't now (CASE-30).</summary>
    public static async Task TakeDownLostAsync(DbSession s, Guid caseId, HashSet<Guid> before, string why, CancellationToken ct)
    {
        var lost = before.Except(await CoveredServicesAsync(s, caseId, ct)).ToList();
        if (lost.Count > 0)
            await CreateTakeDownTasksAsync(s, caseId, lost, why, ct);
    }

    /// <summary>
    /// Take-down tasks (CASE-30) for the case's lead contact (CASE-26), or the user when the case
    /// has none: one for each running publicity whose type needs consent for one of
    /// <paramref name="services"/> (every running record when null: the case is closing), linked to it, and one to stop each
    /// such service that activities are recorded under. A publicity record that already has an
    /// open take-down task gets no second one.
    /// </summary>
    /// <param name="services">The services no longer covered; null when the case is closing.</param>
    public static async Task<int> CreateTakeDownTasksAsync(DbSession s, Guid caseId, IReadOnlyCollection<Guid>? services, string why,
        CancellationToken ct)
    {
        var args = new { caseId, all = services is null, services = (services ?? []).ToArray(), why, userId = s.UserId };
        var owner = """
            coalesce((SELECT a.user_id FROM mcm.case_assignment a
                        JOIN mcm.app_user u ON u.id = a.user_id AND u.status = 'active'
                       WHERE a.case_id = @caseId AND a.is_lead AND a.ended_at IS NULL), @userId)
            """;
        var publicity = await s.Connection.ExecuteAsync(s.Command($"""
            INSERT INTO mcm.task (title, notes, owner_user_id, priority, case_id, publicity_id, created_by_user)
            SELECT 'Take down: ' || pt.name || coalesce(' (' || nullif(btrim(p.where_ran), '') || ')', ''),
                   @why, {owner}, 'high', p.case_id, p.id, @userId
              FROM mcm.publicity p
              JOIN mcm.publicity_type pt ON pt.id = p.type_id
             WHERE p.case_id = @caseId AND p.ended_on IS NULL
               -- Closing takes down all of it; losing consent, what needed it.
               AND (@all OR pt.consent_service_id = ANY(@services))
               AND NOT EXISTS (SELECT 1 FROM mcm.task t WHERE t.publicity_id = p.id AND t.status = 'open')
            """, args, ct));
        // Stopping a service done as activities (search assistance): on withdrawal, each one the
        // form covered; on closing, each one activities were recorded under.
        var stops = await s.Connection.ExecuteAsync(s.Command($"""
            INSERT INTO mcm.task (title, notes, owner_user_id, priority, case_id, stop_service_id, created_by_user)
            SELECT 'Stop ' || lower(cs.name), @why, {owner}, 'high', @caseId, cs.id, @userId
              FROM mcm.consent_service cs
             WHERE EXISTS (SELECT 1 FROM mcm.activity_type at WHERE at.consent_service_id = cs.id)
               AND NOT EXISTS (SELECT 1 FROM mcm.task t
                                WHERE t.case_id = @caseId AND t.stop_service_id = cs.id AND t.status = 'open')
               AND CASE WHEN @all
                        THEN EXISTS (SELECT 1 FROM mcm.activity a JOIN mcm.activity_type at ON at.id = a.type_id
                                      WHERE a.case_id = @caseId AND at.consent_service_id = cs.id)
                        ELSE cs.id = ANY(@services) END
            """, args, ct));
        return publicity + stops;
    }
}

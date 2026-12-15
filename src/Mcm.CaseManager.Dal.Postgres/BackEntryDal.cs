using Dapper;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Dal.Postgres;

public sealed class BackEntryDal(DbSessionFactory sessions) : IBackEntryDal
{
    public async Task<BackEnteredCaseResult> EnterCaseAsync(BackEnteredCaseData data, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(data);
        await using var s = await sessions.BeginAsync(ct);
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                "SELECT mcm.user_has_role(@userId, 'director')", new { userId = s.UserId }, ct)))
            throw new ChangeRefusedException("Only a Director enters cases from the paper files (HIST-1).");
        if (data.OpenedOn > McmTime.LocalDate(DateTimeOffset.UtcNow))
            throw new ChangeRefusedException("The date the case opened can't be in the future.");
        CaseDal.CheckDates(data.MissingSince, data.ReportedOn, null);
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                "SELECT EXISTS (SELECT 1 FROM mcm.case_category WHERE id = @OpeningCategoryId AND NOT retired)", data, ct)))
            throw new ChangeRefusedException("Choose the case's category (CASE-12).");

        await CaseNumbers.LockAsync(s, ct);
        string number;
        if (string.IsNullOrWhiteSpace(data.Number))
            number = await CaseNumbers.NextAsync(s, data.OpenedOn, ct);
        else
        {
            number = CaseNumbers.CheckPaperNumber(data.Number)
                ?? throw new ChangeRefusedException("A case number looks like 24-0315-01: the year, month and day it opened, then its number that day.");
            if (await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                    "SELECT EXISTS (SELECT 1 FROM mcm.case_file WHERE number = @number)", new { number }, ct)))
                throw new ChangeRefusedException($"There is already a case {number}. Check the paper file, or leave the number empty to have one given.");
        }

        // Noon in MCM's time zone, so the date shows as entered whatever the clocks did that day.
        var openedAt = McmTime.StartOfDay(data.OpenedOn).AddHours(12);
        var id = await s.Connection.ExecuteScalarAsync<Guid>(s.Command("""
            INSERT INTO mcm.case_file (number, status, opened_at, opening_category_id, current_category_id,
                                       missing_since, reported_on, back_entered)
            VALUES (@number, 'open', @openedAt, @OpeningCategoryId, @OpeningCategoryId, @MissingSince, @ReportedOn, true)
            RETURNING id
            """, new { number, openedAt = openedAt.UtcDateTime, data.OpeningCategoryId, data.MissingSince, data.ReportedOn }, ct));
        await s.Connection.ExecuteAsync(s.Command("""
            INSERT INTO mcm.case_status_history (case_id, from_status, to_status, reason, changed_at, changed_by)
            VALUES (@id, NULL, 'open', 'Back-entered from the paper file', @openedAt, @userId)
            """, new { id, openedAt = openedAt.UtcDateTime, userId = s.UserId }, ct));
        await s.CommitAsync(ct);
        return new BackEnteredCaseResult(id, number);
    }
}

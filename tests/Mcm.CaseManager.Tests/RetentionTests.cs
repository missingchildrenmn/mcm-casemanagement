using Csla;
using Dapper;
using Mcm.CaseManager.Business.Retention;
using Mcm.CaseManager.Dal;
using static Mcm.CaseManager.Tests.PeopleTests;

namespace Mcm.CaseManager.Tests;

/// <summary>Retention periods, the retention review and legal holds (RET-1, RET-2, RET-4, RET-7).</summary>
[TestClass]
public sealed class RetentionTests
{
    [TestCleanup]
    public async Task ResetAsync()
    {
        // Other tests' records shouldn't come due because of these tests' periods.
        await ExecAsync("DELETE FROM mcm.retention_policy; UPDATE mcm.legal_hold SET released_at = now(), released_by = placed_by WHERE released_at IS NULL", new { });
    }

    private static async Task ExecAsync(string sql, object args)
    {
        await using var s = await TestDatabase.SessionsFor(null).BeginAsync();
        await s.Connection.ExecuteAsync(s.Command(sql, args));
        await s.CommitAsync();
    }

    private static async Task<T> ScalarAsync<T>(string sql, object args)
    {
        await using var s = await TestDatabase.SessionsFor(null).BeginAsync();
        var value = await s.Connection.ExecuteScalarAsync<T>(s.Command(sql, args));
        await s.CommitAsync();
        return value!;
    }

    /// <summary>A case closed <paramref name="yearsAgo"/> years ago (opened a month before).</summary>
    private static async Task<Guid> ClosedCaseAsync(int yearsAgo)
    {
        var id = await TestData.CreateCaseAsync("closed");
        await ExecAsync("""
            UPDATE mcm.case_file SET opened_at = now() - make_interval(years => @yearsAgo) - interval '1 month',
                                     closed_at = now() - make_interval(years => @yearsAgo)
             WHERE id = @id
            """, new { id, yearsAgo });
        return id;
    }

    private static async Task SetPeriodsAsync(Guid admin, Action<RetentionPolicyEdit> change)
    {
        await using var host = HostFor(await SignInAsync(admin));
        var policy = await host.GetDataPortal<RetentionPolicyEdit>().PortalFetchAsync();
        change(policy);
        _ = await policy.SaveAsync();
    }

    private static RetentionPeriodEdit Kind(RetentionPolicyEdit policy, string kind)
        => policy.Periods.Single(p => p.RecordKind == kind && !p.IsCategory);

    [TestMethod]
    public async Task TheAdministratorSetsThePeriodsAndDirectorsReadThem()
    {
        var admin = await TestData.CreateUserAsync("administrator");
        var director = await TestData.CreateUserAsync("director");
        var worker = await TestData.CreateUserAsync("case_worker");

        await using (var host = HostFor(await SignInAsync(worker)))
            await Assert.ThrowsExactlyAsync<Csla.Security.SecurityException>(async () =>
                await host.GetDataPortal<RetentionPolicyEdit>().PortalFetchAsync());

        await using (var host = HostFor(await SignInAsync(admin)))
        {
            var policy = await host.GetDataPortal<RetentionPolicyEdit>().PortalFetchAsync();
            CollectionAssert.AreEqual(RetentionKinds.All.ToList(), policy.Periods.Where(p => !p.IsCategory).Select(p => p.RecordKind).ToList());
            Assert.IsTrue(policy.Periods.All(p => p.Years is null), "Until a period is set, records are kept indefinitely.");
            Assert.IsTrue(policy.Periods.Any(p => p.IsCategory), "Closed cases can have a period for each closing category.");
            Assert.IsFalse(Kind(policy, RetentionKinds.Case).CanChooseAction, "RET-8: closed cases are always reduced to statistics.");

            Kind(policy, RetentionKinds.Case).Years = 0;
            Assert.IsFalse(policy.IsSavable);
            Kind(policy, RetentionKinds.Case).Years = 20;
            Kind(policy, RetentionKinds.Case).Action = RetentionKinds.Destroy;
            Kind(policy, RetentionKinds.Inquiry).Years = 5;
            Kind(policy, RetentionKinds.Inquiry).Action = RetentionKinds.Destroy;
            var category = policy.Periods.First(p => p.IsCategory);
            category.Years = 30;
            policy = await policy.SaveAsync();
            Assert.AreEqual(RetentionKinds.Statistics, await ScalarAsync<string>(
                "SELECT action FROM mcm.retention_policy WHERE record_kind = 'case' AND closing_category_id IS NULL", new { }),
                "The server keeps closed cases to statistics whatever is sent.");

            policy = await host.GetDataPortal<RetentionPolicyEdit>().PortalFetchAsync();
            Assert.AreEqual(20, Kind(policy, RetentionKinds.Case).Years);
            Assert.AreEqual(5, Kind(policy, RetentionKinds.Inquiry).Years);
            Assert.AreEqual(RetentionKinds.Destroy, Kind(policy, RetentionKinds.Inquiry).Action);
            Assert.AreEqual(30, policy.Periods.Single(p => p.ClosingCategoryId == category.ClosingCategoryId).Years);

            // Emptying a category's period makes it follow the period for all closed cases.
            policy.Periods.Single(p => p.ClosingCategoryId == category.ClosingCategoryId).Years = null;
            _ = await policy.SaveAsync();
            Assert.AreEqual(0, await ScalarAsync<int>(
                "SELECT count(*)::int FROM mcm.retention_policy WHERE closing_category_id IS NOT NULL", new { }));
        }

        await using (var host = HostFor(await SignInAsync(director)))
        {
            var policy = await host.GetDataPortal<RetentionPolicyEdit>().PortalFetchAsync();
            Assert.AreEqual(20, Kind(policy, RetentionKinds.Case).Years, "Directors read the periods.");
            Kind(policy, RetentionKinds.Case).Years = 1;
            await Assert.ThrowsExactlyAsync<Csla.Security.SecurityException>(async () => await policy.SaveAsync(), "Only the Administrator sets them.");
        }
    }

    [TestMethod]
    public async Task TheReviewListsClosedCasesPastTheirPeriodAndWhatHoldsThem()
    {
        var admin = await TestData.CreateUserAsync("administrator");
        var director = await TestData.CreateUserAsync("director");
        var worker = await TestData.CreateUserAsync("case_worker");

        var old = await ClosedCaseAsync(25);
        var recent = await ClosedCaseAsync(1);
        var open = await TestData.CreateCaseAsync();
        await ExecAsync("UPDATE mcm.case_file SET opened_at = now() - interval '30 years' WHERE id = @open", new { open });
        var withPep = await ClosedCaseAsync(25);
        var person = await TestData.CreatePersonAsync("Ember", "Quillfeather");
        await ExecAsync("""
            INSERT INTO mcm.case_participant (case_id, person_id, role) VALUES (@withPep, @person, 'subject');
            INSERT INTO mcm.pep (person_id, reason, designated_by) VALUES (@person, 'Synthetic test PEP.', @director);
            """, new { withPep, person, director });
        var related = await ClosedCaseAsync(25);
        await ExecAsync("""
            INSERT INTO mcm.related_case (case_a, case_b, reason, linked_by) SELECT least(@related, @open), greatest(@related, @open), 'Same family (synthetic).', @director
            """, new { related, open, director });

        // A PEP who calls in a tip attached to the case holds it too, though never a participant.
        var viaTip = await ClosedCaseAsync(25);
        var caller = await TestData.CreatePersonAsync("Sable", "Thornbury");
        await ExecAsync("""
            WITH t AS (SELECT id FROM mcm.inquiry_type WHERE code = 'tip'),
            i AS (INSERT INTO mcm.inquiry (number, received_at, type_id, first_type_id, caller_person_id)
                  SELECT @number, now() - interval '26 years', t.id, t.id, @caller FROM t RETURNING id)
            INSERT INTO mcm.tip_case (inquiry_id, case_id, attached_by) SELECT i.id, @viaTip, @director FROM i;
            INSERT INTO mcm.pep (person_id, reason, designated_by) VALUES (@caller, 'Synthetic test PEP.', @director);
            """, new { number = "RT-" + Guid.NewGuid().ToString("N")[..10], caller, viaTip, director });

        var reviewers = new[] { old, recent, open, withPep, related, viaTip };
        await using var host = HostFor(await SignInAsync(director));
        var portal = host.GetDataPortal<RetentionReview>();
        var review = await portal.PortalFetchAsync();
        Assert.IsFalse(review.Due.Any(d => reviewers.Contains(d.RecordId)), "With no period set, nothing comes due.");

        await SetPeriodsAsync(admin, p => Kind(p, RetentionKinds.Case).Years = 20);
        review = await portal.PortalFetchAsync();
        var due = review.Due.Where(d => reviewers.Contains(d.RecordId)).ToDictionary(d => d.RecordId);
        CollectionAssert.AreEquivalent(new[] { old, withPep, related, viaTip }, due.Keys.ToArray(), "RET-7: an open case is never listed; a recent closure isn't due.");
        Assert.IsFalse(due[old].IsHeld);
        Assert.AreEqual(RetentionKinds.Statistics, due[old].Action);
        StringAssert.Contains(due[withPep].AutomaticHold, "PEP", "RET-4: held while someone on it is a PEP.");
        StringAssert.Contains(due[related].AutomaticHold, "related case", "RET-4: held while a related case is open.");
        StringAssert.Contains(due[viaTip].AutomaticHold, "PEP", "A PEP on an attached tip holds the case.");
        Assert.IsTrue(await ScalarAsync<bool>("""
            SELECT EXISTS (SELECT 1 FROM audit.access_log WHERE user_id = @director AND action = 'report'
                              AND detail = 'retention review' AND record_type = 'case' AND @old = ANY(record_ids))
            """, new { director, old }), "Opening the review is logged, naming the cases it lists.");

        // A legal hold, placed and released by a Director only.
        await using (var workerHost = HostFor(await SignInAsync(worker)))
        {
            await Assert.ThrowsExactlyAsync<Csla.Security.SecurityException>(async () =>
                await workerHost.GetDataPortal<RetentionReview>().PortalFetchAsync());
            await Assert.ThrowsExactlyAsync<Csla.Security.SecurityException>(async () =>
                await workerHost.GetDataPortal<LegalHoldCommand>().PortalExecuteAsync(old, "Not mine to place."));
        }
        var holds = host.GetDataPortal<LegalHoldCommand>();
        await Assert.ThrowsExactlyAsync<DataPortalException>(async () => await holds.PortalExecuteAsync(old, " "), "A hold needs a reason.");
        await Assert.ThrowsExactlyAsync<DataPortalException>(async () => await holds.PortalExecuteAsync(Guid.NewGuid(), "No such record."));
        _ = await holds.PortalExecuteAsync(old, "Synthetic: a records request is pending.");
        await Assert.ThrowsExactlyAsync<DataPortalException>(async () => await holds.PortalExecuteAsync(old, "Again."), "One hold at a time.");
        review = await portal.PortalFetchAsync();
        var held = review.Due.Single(d => d.RecordId == old);
        Assert.IsTrue(held.IsHeld);
        Assert.AreEqual("Synthetic: a records request is pending.", held.LegalHoldReason);
        var hold = review.Holds.Single(h => h.RecordId == old);
        StringAssert.StartsWith(hold.Label, "Case ");
        await Assert.ThrowsExactlyAsync<Npgsql.PostgresException>(async () =>
            await ExecAsync("DELETE FROM mcm.legal_hold WHERE id = @id", new { id = hold.Id }), "A hold is never deleted.");
        await Assert.ThrowsExactlyAsync<Npgsql.PostgresException>(async () =>
            await ExecAsync("UPDATE mcm.legal_hold SET reason = 'Changed' WHERE id = @id", new { id = hold.Id }), "Nor rewritten.");
        _ = await holds.PortalExecuteAsync(hold.Id, "Request answered.", true);
        await Assert.ThrowsExactlyAsync<Npgsql.PostgresException>(async () =>
            await ExecAsync("UPDATE mcm.legal_hold SET released_at = NULL, released_by = NULL WHERE id = @id", new { id = hold.Id }),
            "A released hold stays released.");
        review = await portal.PortalFetchAsync();
        Assert.IsFalse(review.Due.Single(d => d.RecordId == old).IsHeld);
        Assert.IsFalse(review.Holds.Any(h => h.RecordId == old));

        // RET-7: reopening stops the clock; closing again starts it over.
        await ExecAsync("UPDATE mcm.case_file SET status = 'open', closed_at = NULL, closing_category_id = NULL WHERE id = @old", new { old });
        review = await portal.PortalFetchAsync();
        Assert.IsFalse(review.Due.Any(d => d.RecordId == old));
        await ExecAsync("""
            UPDATE mcm.case_file SET status = 'closed', closed_at = now(), closing_category_id = current_category_id WHERE id = @old
            """, new { old });
        review = await portal.PortalFetchAsync();
        Assert.IsFalse(review.Due.Any(d => d.RecordId == old));
    }

    [TestMethod]
    public async Task TeamRecordsComeDueOnlyAfterThePersonLeavesTheTeam()
    {
        var admin = await TestData.CreateUserAsync("administrator");
        var director = await TestData.CreateUserAsync("director");
        var current = await TestData.CreatePersonAsync("Rowan", "Ashgrove");
        var former = await TestData.CreatePersonAsync("Linden", "Marsh");
        await ExecAsync("""
            INSERT INTO mcm.person_affiliation (person_id, affiliation_type_id, started_on, ended_on)
            SELECT p.id, t.id, DATE '2005-01-01', CASE WHEN p.id = @former THEN DATE '2012-06-30' END
              FROM mcm.person p, mcm.affiliation_type t WHERE p.id IN (@current, @former) AND t.name = 'Volunteer';
            INSERT INTO mcm.person_training (person_id, training_type_id, completed_on)
            SELECT p.id, t.id, DATE '2006-03-01'
              FROM mcm.person p, mcm.training_type t WHERE p.id IN (@current, @former) AND t.name = 'Volunteer orientation';
            """, new { current, former });
        await SetPeriodsAsync(admin, p => Kind(p, RetentionKinds.Training).Years = 7);

        await using var host = HostFor(await SignInAsync(director));
        var review = await host.GetDataPortal<RetentionReview>().PortalFetchAsync();
        var training = review.Due.Where(d => d.RecordKind == RetentionKinds.Training && (d.PersonId == current || d.PersonId == former)).ToList();
        Assert.AreEqual(1, training.Count, "A current volunteer's records aren't due.");
        Assert.AreEqual(former, training[0].PersonId);
        Assert.AreEqual(new DateTime(2012, 6, 30), training[0].ClockOn, "Counted from the end of the last team position.");
        Assert.AreEqual(new DateTime(2019, 6, 30), training[0].DueOn);
        Assert.AreEqual(RetentionKinds.Destroy, training[0].Action);
        StringAssert.Contains(training[0].Label, "Linden Marsh");
        Assert.AreEqual($"people/{former}", training[0].Link);

        // A record on legal hold can't be deleted by any path.
        var record = training[0].RecordId;
        _ = await host.GetDataPortal<LegalHoldCommand>().PortalExecuteAsync(record, "Synthetic: an employment claim.");
        await Assert.ThrowsExactlyAsync<Npgsql.PostgresException>(async () =>
            await ExecAsync("DELETE FROM mcm.person_training WHERE id = @record", new { record }));

        // The former volunteer, now a Director, doesn't review their own records: another Director does.
        var formerDirector = await TestData.CreateUserAsync("director");
        await ExecAsync("UPDATE mcm.app_user SET person_id = @former WHERE id = @formerDirector", new { former, formerDirector });
        await using var ownHost = HostFor(await SignInAsync(formerDirector));
        var own = await ownHost.GetDataPortal<RetentionReview>().PortalFetchAsync();
        Assert.IsFalse(own.Due.Any(d => d.PersonId == former));
        Assert.IsFalse(own.Holds.Any(h => h.RecordId == record));
        Assert.IsTrue(own.Hidden >= 1 && own.HiddenHolds >= 1, "Counted, not listed.");
    }
}

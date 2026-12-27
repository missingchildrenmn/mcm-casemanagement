using Csla;
using Dapper;
using Mcm.CaseManager.Business.Reports;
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

    private static async Task<bool> ExistsAsync(string sql, object args)
    {
        await using var owner = await TestDatabase.OpenAsync(TestDatabase.OwnerConnectionString);
        return await owner.ExecuteScalarAsync<bool>(sql, args);
    }

    [TestMethod]
    public async Task ADirectorReducesAClosedCaseToStatisticsAndItsContentIsGone()
    {
        var admin = await TestData.CreateUserAsync("administrator");
        var director = await TestData.CreateUserAsync("director");
        var worker = await TestData.CreateUserAsync("case_worker");
        await SetPeriodsAsync(admin, p => Kind(p, RetentionKinds.Case).Years = 20);

        // A case closed 25 years ago (in 2001 or so), opened from an inquiry, with a participant
        // only on this case, one also on a kept case, notes, a file only its, a file shared with
        // the kept case, a tag, and a volunteer's hours.
        var reduce = await ClosedCaseAsync(25);
        var kept = await TestData.CreateCaseAsync();
        var only = await TestData.CreatePersonAsync("Wren", "Halloway");
        var shared = await TestData.CreatePersonAsync("Corin", "Ashby");
        var caller = await TestData.CreatePersonAsync("Ivo", "Pennick");
        var volunteerUser = await TestData.CreateUserAsync("case_worker");
        var volunteer = await TestData.CreatePersonAsync("Tamsin", "Reed");
        var interpreter = await TestData.CreatePersonAsync("Oriel", "Fenwick");
        await TestData.AssignAsync(reduce, volunteerUser);
        await TestData.AssignAsync(kept, volunteerUser);
        Guid inquiry, ownFile, sharedFile, timeEntry, otherEntry;
        await using (var s = await TestDatabase.SessionsFor(null).BeginAsync())
        {
            await s.Connection.ExecuteAsync(s.Command("""
                UPDATE mcm.app_user SET person_id = @volunteer WHERE id = @volunteerUser;
                INSERT INTO mcm.case_participant (case_id, person_id, role) VALUES (@reduce, @only, 'subject'), (@reduce, @shared, 'relative'), (@kept, @shared, 'relative');
                INSERT INTO mcm.person_alias (person_id, name) VALUES (@only, 'Wrenny');
                INSERT INTO mcm.contact_method (person_id, kind, value) VALUES (@only, 'phone', '555-0100');
                -- An old number, deleted long before: its history goes with the person too.
                WITH o AS (INSERT INTO mcm.contact_method (person_id, kind, value) VALUES (@only, 'phone', '555-0177') RETURNING id)
                DELETE FROM mcm.contact_method WHERE id IN (SELECT id FROM o);
                INSERT INTO mcm.activity (case_id, type_id, occurred_at, narrative, interpreter_used, interpreter_person_id)
                SELECT @reduce, (SELECT id FROM mcm.activity_type WHERE NOT retired ORDER BY sort_order, name LIMIT 1),
                       now() - interval '25 years 2 months', 'Synthetic narrative that must be destroyed.', true, @interpreter;
                -- The interpreter also worked on an inquiry that is kept (no case): they stay.
                WITH t AS (SELECT id FROM mcm.inquiry_type WHERE code = 'help_request'),
                i AS (INSERT INTO mcm.inquiry (number, received_at, type_id, first_type_id, description)
                      SELECT @otherNumber, now() - interval '1 month', t.id, t.id, 'Synthetic other call.' FROM t RETURNING id)
                INSERT INTO mcm.activity (inquiry_id, type_id, occurred_at, narrative, interpreter_used, interpreter_person_id)
                SELECT i.id, (SELECT id FROM mcm.activity_type WHERE NOT retired ORDER BY sort_order, name LIMIT 1),
                       now() - interval '1 month', 'Synthetic kept narrative.', true, @interpreter FROM i;
                """, new { volunteer, volunteerUser, reduce, kept, only, shared, interpreter, otherNumber = "RO-" + Guid.NewGuid().ToString("N")[..10] }));
            inquiry = await s.Connection.ExecuteScalarAsync<Guid>(s.Command("""
                WITH t AS (SELECT id FROM mcm.inquiry_type WHERE code = 'help_request'),
                i AS (INSERT INTO mcm.inquiry (number, received_at, type_id, first_type_id, caller_person_id, description, status, closed_at)
                      SELECT @number, now() - interval '25 years 1 month', t.id, t.id, @caller, 'Synthetic call details.', 'closed',
                             now() - interval '25 years 1 month' FROM t RETURNING id)
                INSERT INTO mcm.intake (inquiry_id, assessed_at, decision, reason, case_id, recorded_by)
                SELECT i.id, now() - interval '25 years 1 month', 'accept', 'Synthetic.', @reduce, @director FROM i
                RETURNING inquiry_id
                """, new { number = "RD-" + Guid.NewGuid().ToString("N")[..10], caller, reduce, director }));
            ownFile = await s.Connection.ExecuteScalarAsync<Guid>(s.Command("""
                INSERT INTO mcm.document (file_name, content_type, size_bytes) VALUES ('synthetic-note.txt', 'text/plain', 5) RETURNING id
                """, new { }));
            sharedFile = await s.Connection.ExecuteScalarAsync<Guid>(s.Command("""
                INSERT INTO mcm.document (file_name, content_type, size_bytes) VALUES ('synthetic-shared.txt', 'text/plain', 5) RETURNING id
                """, new { }));
            await s.Connection.ExecuteAsync(s.Command("""
                INSERT INTO mcm.document_chunk (document_id, seq, data) VALUES (@ownFile, 0, '\x68656c6c6f'::bytea), (@sharedFile, 0, '\x68656c6c6f'::bytea);
                INSERT INTO mcm.document_link (document_id, case_id) VALUES (@ownFile, @reduce), (@sharedFile, @reduce), (@sharedFile, @kept);
                """, new { ownFile, sharedFile, reduce, kept }));
            timeEntry = await s.Connection.ExecuteScalarAsync<Guid>(s.Command("""
                INSERT INTO mcm.time_entry (person_id, worked_on, hours, time_type_id, case_id, note, entered_by)
                SELECT @volunteer, (now() - interval '25 years 1 month')::date, 3, (SELECT id FROM mcm.time_type WHERE name = 'Case work'),
                       @reduce, 'Synthetic note about the family.', @volunteerUser
                RETURNING id
                """, new { volunteer, reduce, volunteerUser }));
            // Hours on the destroyed case's activity, charged to the kept case: they keep that case.
            otherEntry = await s.Connection.ExecuteScalarAsync<Guid>(s.Command("""
                UPDATE mcm.activity SET recorded_by = @volunteerUser WHERE case_id = @reduce;
                INSERT INTO mcm.time_entry (person_id, worked_on, hours, time_type_id, case_id, activity_id, entered_by)
                SELECT @volunteer, (now() - interval '25 years 1 month')::date, 2, (SELECT id FROM mcm.time_type WHERE name = 'Case work'),
                       @kept, (SELECT id FROM mcm.activity WHERE case_id = @reduce LIMIT 1), @volunteerUser
                RETURNING id
                """, new { volunteer, reduce, kept, volunteerUser }));
            await s.CommitAsync();
        }
        // A case lookup by name that found it (CASE-27).
        await using (var app = await TestDatabase.OpenAsync(TestDatabase.AppConnectionString))
            await app.ExecuteAsync("""
                SELECT audit.write_access(@director, NULL, NULL, 'case-lookup', 'case', ARRAY[@reduce]::uuid[], NULL, 'by hand: name "Wren Halloway", number ""');
                SELECT audit.write_access(@director, NULL, NULL, 'search', 'person', ARRAY[@only]::uuid[], NULL, 'people: "Wrenny Halloway"');
                """, new { director, reduce, only });

        var year = DateTime.Today.Year - 25;
        await using var host = HostFor(await SignInAsync(director));
        var command = host.GetDataPortal<RetentionApplyCommand>();
        var reportBefore = await host.GetDataPortal<StatisticsReport>().PortalFetchAsync(
            new DateTime(year - 1, 1, 1), new DateTime(year + 1, 12, 31), true, false);

        await using (var workerHost = HostFor(await SignInAsync(worker)))
            await Assert.ThrowsExactlyAsync<Csla.Security.SecurityException>(async () =>
                await workerHost.GetDataPortal<RetentionApplyCommand>().PortalExecuteAsync(new[] { reduce }, new[] { RetentionKinds.Statistics }));
        await Assert.ThrowsExactlyAsync<DataPortalException>(async () => await command.PortalExecuteAsync(new[] { kept }, new[] { RetentionKinds.Statistics }), "RET-7: an open case.");
        var recent = await ClosedCaseAsync(1);
        await Assert.ThrowsExactlyAsync<DataPortalException>(async () => await command.PortalExecuteAsync(new[] { reduce, recent }, new[] { RetentionKinds.Statistics, RetentionKinds.Statistics }),
            "Not due: refused, and the case that was due is untouched (all or none).");
        Assert.IsTrue(await ExistsAsync("SELECT EXISTS (SELECT 1 FROM mcm.case_file WHERE id = @reduce)", new { reduce }));
        _ = await host.GetDataPortal<LegalHoldCommand>().PortalExecuteAsync(reduce, "Synthetic: litigation.");
        await Assert.ThrowsExactlyAsync<DataPortalException>(async () => await command.PortalExecuteAsync(new[] { reduce }, new[] { RetentionKinds.Statistics }), "RET-4: held.");
        var review = await host.GetDataPortal<RetentionReview>().PortalFetchAsync();
        var row = review.Due.Single(d => d.RecordId == reduce);
        Assert.IsFalse(row.CanApply);
        Assert.AreEqual(1, row.FilesKept, "RET-5: the shared file stays, and the review says so.");
        _ = await host.GetDataPortal<LegalHoldCommand>().PortalExecuteAsync(row.LegalHoldId!.Value, "Settled.", true);

        // RET-4: a hold on the inquiry that goes with the case holds the case too.
        await ExecAsync("""
            INSERT INTO mcm.legal_hold (record_kind, record_id, reason, placed_by) VALUES ('inquiry', @inquiry, 'Synthetic: subpoena.', @director)
            """, new { inquiry, director });
        row = (await host.GetDataPortal<RetentionReview>().PortalFetchAsync()).Due.Single(d => d.RecordId == reduce);
        Assert.IsNotNull(row.AutomaticHold);
        Assert.IsFalse(row.CanApply);
        await Assert.ThrowsExactlyAsync<DataPortalException>(async () => await command.PortalExecuteAsync(new[] { reduce }, new[] { RetentionKinds.Statistics }), "RET-4: its inquiry is held.");
        await ExecAsync("""
            UPDATE mcm.legal_hold SET released_at = now(), released_by = @director, release_reason = 'Done.' WHERE record_id = @inquiry
            """, new { inquiry, director });

        // The purge can't sweep up a change made earlier in the same transaction.
        await using (var s = await TestDatabase.SessionsFor(director).BeginAsync())
        {
            await s.Connection.ExecuteAsync(s.Command("INSERT INTO mcm.contact_method (person_id, kind, value) VALUES (@shared, 'phone', '555-0142')", new { shared }));
            var ex = await Assert.ThrowsExactlyAsync<Npgsql.PostgresException>(async () =>
                await s.Connection.ExecuteScalarAsync<int>(s.Command("SELECT mcm.apply_retention(@ids, @actions)", new { ids = new[] { reduce }, actions = new[] { "statistics" } })));
            Assert.AreEqual("MM001", ex.SqlState);
            StringAssert.Contains(ex.MessageText, "transaction of its own");
        }

        var result = await command.PortalExecuteAsync(new[] { reduce }, new[] { RetentionKinds.Statistics });
        Assert.AreEqual(1, result.Applied);

        // Destroyed: the case, its inquiry, its notes, the file only its, the people only on it.
        Assert.IsFalse(await ExistsAsync("SELECT EXISTS (SELECT 1 FROM mcm.case_file WHERE id = @reduce)", new { reduce }));
        Assert.IsFalse(await ExistsAsync("SELECT EXISTS (SELECT 1 FROM mcm.inquiry WHERE id = @inquiry)", new { inquiry }));
        Assert.IsFalse(await ExistsAsync("SELECT EXISTS (SELECT 1 FROM mcm.activity WHERE narrative = 'Synthetic narrative that must be destroyed.')", new { }));
        Assert.IsFalse(await ExistsAsync("SELECT EXISTS (SELECT 1 FROM mcm.document WHERE id = @ownFile) OR EXISTS (SELECT 1 FROM mcm.document_chunk WHERE document_id = @ownFile)", new { ownFile }));
        Assert.IsFalse(await ExistsAsync("SELECT EXISTS (SELECT 1 FROM mcm.person WHERE id IN (@only, @caller))", new { only, caller }));
        Assert.IsFalse(await ExistsAsync("SELECT EXISTS (SELECT 1 FROM mcm.person_alias WHERE person_id = @only)", new { only }));
        Assert.IsFalse(await ExistsAsync("SELECT EXISTS (SELECT 1 FROM mcm.legal_hold WHERE record_id = @reduce)", new { reduce }), "Its released hold too.");
        // Kept: the person on a kept case, the shared file, the volunteer's hours (without the case or the note).
        Assert.IsTrue(await ExistsAsync("SELECT EXISTS (SELECT 1 FROM mcm.person WHERE id = @shared)", new { shared }));
        Assert.IsTrue(await ExistsAsync("SELECT EXISTS (SELECT 1 FROM mcm.document_link WHERE document_id = @sharedFile AND case_id = @kept)", new { sharedFile, kept }));
        Assert.IsTrue(await ExistsAsync("SELECT EXISTS (SELECT 1 FROM mcm.time_entry WHERE id = @timeEntry AND case_id IS NULL AND note IS NULL AND hours = 3)", new { timeEntry }));
        Assert.IsTrue(await ExistsAsync("SELECT EXISTS (SELECT 1 FROM mcm.time_entry WHERE id = @otherEntry AND case_id = @kept AND activity_id IS NULL)", new { otherEntry, kept }));
        Assert.IsTrue(await ExistsAsync("SELECT EXISTS (SELECT 1 FROM mcm.person WHERE id = @interpreter)", new { interpreter }));

        // RET-3, AUD-7: the change log keeps what kind of record went, when and by whom, not its content.
        Assert.IsFalse(await ExistsAsync("""
            SELECT EXISTS (SELECT 1 FROM audit.change_log
                            WHERE old_values::text LIKE '%Synthetic narrative%' OR new_values::text LIKE '%Synthetic narrative%'
                               OR old_values::text LIKE '%Halloway%' OR new_values::text LIKE '%Halloway%'
                               OR old_values::text LIKE '%555-0177%' OR new_values::text LIKE '%555-0177%'
                               OR old_values::text LIKE '%Synthetic call details%' OR new_values::text LIKE '%Synthetic call details%'
                               OR old_values::text LIKE '%about the family%' OR new_values::text LIKE '%about the family%')
            """, new { }));
        Assert.IsTrue(await ExistsAsync("""
            SELECT EXISTS (SELECT 1 FROM audit.change_log WHERE table_name = 'mcm.case_file' AND record_id = @reduce AND operation = 'delete'
                                                              AND old_values = '{"destroyed": true}' AND user_id = @director)
            """, new { reduce, director }));
        Assert.IsTrue(await ExistsAsync("SELECT EXISTS (SELECT 1 FROM mcm.destruction WHERE approved_by = @director AND record_kind = 'case' AND records = 1)", new { director }));
        Assert.IsFalse(await ExistsAsync("SELECT EXISTS (SELECT 1 FROM audit.access_log WHERE detail LIKE '%Halloway%')", new { }));
        Assert.IsTrue(await ExistsAsync("""
            SELECT (SELECT first_broken_id IS NULL FROM audit.verify_chain('change')) AND (SELECT first_broken_id IS NULL FROM audit.verify_chain('access'))
            """, new { }), "AUD-3: both chains still verify.");

        // RET-9: the reports count it as before.
        var reportAfter = await host.GetDataPortal<StatisticsReport>().PortalFetchAsync(
            new DateTime(year - 1, 1, 1), new DateTime(year + 1, 12, 31), true, false);
        Assert.AreEqual(
            reportBefore.Tables.Single(t => t.Key == ReportTables.CasesClosedByCategory).Total,
            reportAfter.Tables.Single(t => t.Key == ReportTables.CasesClosedByCategory).Total);
        Assert.AreEqual(
            reportBefore.Tables.Single(t => t.Key == ReportTables.ActivitiesByType).Total,
            reportAfter.Tables.Single(t => t.Key == ReportTables.ActivitiesByType).Total);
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

    [TestMethod]
    public async Task ADirectorAppliesThePolicyToInquiriesTipsAndTeamRecords()
    {
        var admin = await TestData.CreateUserAsync("administrator");
        var director = await TestData.CreateUserAsync("director");
        await SetPeriodsAsync(admin, p =>
        {
            Kind(p, RetentionKinds.Inquiry).Years = 5;
            Kind(p, RetentionKinds.Inquiry).Action = RetentionKinds.Destroy;
            Kind(p, RetentionKinds.Tip).Years = 5;
            Kind(p, RetentionKinds.Tip).Action = RetentionKinds.Statistics;
            Kind(p, RetentionKinds.Training).Years = 7;
            Kind(p, RetentionKinds.Training).Action = RetentionKinds.Destroy;
        });

        // Team records have nothing the reports count: destroy is their only action.
        await using (var adminHost = HostFor(await SignInAsync(admin)))
        {
            var policy = await adminHost.GetDataPortal<RetentionPolicyEdit>().PortalFetchAsync();
            Assert.IsFalse(Kind(policy, RetentionKinds.Training).CanChooseAction);
            Assert.IsTrue(Kind(policy, RetentionKinds.Tip).CanChooseAction);
            Kind(policy, RetentionKinds.Training).Action = RetentionKinds.Statistics;
            Assert.IsFalse(policy.IsSavable);
        }
        await Assert.ThrowsExactlyAsync<Npgsql.PostgresException>(async () =>
            await ExecAsync("UPDATE mcm.retention_policy SET action = 'statistics' WHERE record_kind = 'training'", new { }));

        // An inquiry closed 8 years ago, with a caller only on it and a file only its; a tip closed
        // 8 years ago; a former volunteer's training with a certificate file.
        var caller = await TestData.CreatePersonAsync("Perrin", "Wexley");
        var tipCaller = await TestData.CreatePersonAsync("Lark", "Ostrander");
        var former = await TestData.CreatePersonAsync("Hollis", "Brandvold");
        Guid inquiry, tip, training, file, certificate;
        await using (var s = await TestDatabase.SessionsFor(null).BeginAsync())
        {
            const string NewInquiry = """
                WITH t AS (SELECT id FROM mcm.inquiry_type WHERE code = @code)
                INSERT INTO mcm.inquiry (number, received_at, type_id, first_type_id, caller_person_id, description, status, closed_at)
                SELECT @number, now() - interval '8 years 1 month', t.id, t.id, @caller, @description, 'closed', now() - interval '8 years' FROM t
                RETURNING id
                """;
            inquiry = await s.Connection.ExecuteScalarAsync<Guid>(s.Command(NewInquiry,
                new { code = "help_request", number = "RA-" + Guid.NewGuid().ToString("N")[..10], caller, description = "Kestrelmoor inquiry text to destroy." }));
            tip = await s.Connection.ExecuteScalarAsync<Guid>(s.Command(NewInquiry,
                new { code = "tip", number = "RA-" + Guid.NewGuid().ToString("N")[..10], caller = tipCaller, description = "Kestrelmoor tip text to reduce." }));
            await s.Connection.ExecuteAsync(s.Command("""
                INSERT INTO mcm.activity (inquiry_id, type_id, occurred_at, narrative)
                SELECT @inquiry, (SELECT id FROM mcm.activity_type WHERE NOT retired ORDER BY sort_order, name LIMIT 1),
                       now() - interval '8 years 1 month', 'Kestrelmoor inquiry narrative.';
                INSERT INTO mcm.inquiry_intake_form (inquiry_id, given_name, family_name, scars_birthmarks) VALUES (@inquiry, 'Example', 'Kestrelmoor', 'Kestrelmoor scar.');
                INSERT INTO mcm.inquiry_intake_contact (inquiry_id, given_name) VALUES (@inquiry, 'Kestrelmoor contact');
                INSERT INTO mcm.person_affiliation (person_id, affiliation_type_id, started_on, ended_on)
                SELECT @former, t.id, DATE '2005-01-01', DATE '2012-06-30' FROM mcm.affiliation_type t WHERE t.name = 'Volunteer';
                """, new { inquiry, former }));
            training = await s.Connection.ExecuteScalarAsync<Guid>(s.Command("""
                INSERT INTO mcm.person_training (person_id, training_type_id, completed_on, notes)
                SELECT @former, t.id, DATE '2006-03-01', 'Kestrelmoor training notes.' FROM mcm.training_type t WHERE t.name = 'Volunteer orientation'
                RETURNING id
                """, new { former }));
            file = await s.Connection.ExecuteScalarAsync<Guid>(s.Command(
                "INSERT INTO mcm.document (file_name, content_type, size_bytes) VALUES ('synthetic-inquiry.txt', 'text/plain', 5) RETURNING id", new { }));
            certificate = await s.Connection.ExecuteScalarAsync<Guid>(s.Command(
                "INSERT INTO mcm.document (file_name, content_type, size_bytes) VALUES ('synthetic-certificate.txt', 'text/plain', 5) RETURNING id", new { }));
            await s.Connection.ExecuteAsync(s.Command("""
                INSERT INTO mcm.document_chunk (document_id, seq, data) VALUES (@file, 0, '\x68656c6c6f'::bytea), (@certificate, 0, '\x68656c6c6f'::bytea);
                INSERT INTO mcm.document_link (document_id, inquiry_id) VALUES (@file, @inquiry);
                INSERT INTO mcm.document_link (document_id, team_kind, team_record_id) VALUES (@certificate, 'training', @training);
                """, new { file, certificate, inquiry, training }));
            await s.CommitAsync();
        }

        var year = DateTime.Today.Year - 8;
        await using var host = HostFor(await SignInAsync(director));
        var report = host.GetDataPortal<StatisticsReport>();
        var before = await report.PortalFetchAsync(new DateTime(year - 1, 1, 1), new DateTime(year + 1, 12, 31), true, false);

        var review = await host.GetDataPortal<RetentionReview>().PortalFetchAsync();
        var due = review.Due.Where(d => d.RecordId == inquiry || d.RecordId == tip || d.RecordId == training).ToDictionary(d => d.RecordId);
        Assert.AreEqual(3, due.Count);
        Assert.IsTrue(due.Values.All(d => d.CanApply));
        Assert.AreEqual(RetentionKinds.Destroy, due[inquiry].Action);
        Assert.AreEqual(RetentionKinds.Statistics, due[tip].Action);

        // All or none: a held record refuses the lot.
        var command = host.GetDataPortal<RetentionApplyCommand>();
        _ = await host.GetDataPortal<LegalHoldCommand>().PortalExecuteAsync(training, "Synthetic: an employment claim.");
        await Assert.ThrowsExactlyAsync<DataPortalException>(async () => await command.PortalExecuteAsync(new[] { inquiry, tip, training }, new[] { RetentionKinds.Destroy, RetentionKinds.Statistics, RetentionKinds.Destroy }));
        Assert.IsTrue(await ExistsAsync("SELECT EXISTS (SELECT 1 FROM mcm.inquiry WHERE id = @inquiry)", new { inquiry }));
        var hold = (await host.GetDataPortal<RetentionReview>().PortalFetchAsync()).Holds.Single(h => h.RecordId == training);
        _ = await host.GetDataPortal<LegalHoldCommand>().PortalExecuteAsync(hold.Id, "Settled.", true);

        // The former volunteer, now a Director, can't apply it to their own records.
        var formerDirector = await TestData.CreateUserAsync("director");
        await ExecAsync("UPDATE mcm.app_user SET person_id = @former WHERE id = @formerDirector", new { former, formerDirector });
        await using (var ownHost = HostFor(await SignInAsync(formerDirector)))
            await Assert.ThrowsExactlyAsync<DataPortalException>(async () =>
                await ownHost.GetDataPortal<RetentionApplyCommand>().PortalExecuteAsync(new[] { training }, new[] { RetentionKinds.Destroy }));

        // What was confirmed must still be the policy.
        await Assert.ThrowsExactlyAsync<DataPortalException>(async () =>
            await command.PortalExecuteAsync(new[] { inquiry, tip, training }, new[] { RetentionKinds.Destroy, RetentionKinds.Destroy, RetentionKinds.Destroy }));

        // A PEP link to a kept case made through the tip once (PEP-5) stays, without the tip.
        var keptCase = await TestData.CreateCaseAsync();
        await ExecAsync("INSERT INTO mcm.pep_link (person_id, case_id, via_inquiry_id) VALUES (@former, @keptCase, @tip)", new { former, keptCase, tip });

        var result = await command.PortalExecuteAsync(new[] { inquiry, tip, training }, new[] { RetentionKinds.Destroy, RetentionKinds.Statistics, RetentionKinds.Destroy });
        Assert.IsTrue(await ExistsAsync("SELECT EXISTS (SELECT 1 FROM mcm.pep_link WHERE case_id = @keptCase AND person_id = @former AND via_inquiry_id IS NULL)", new { keptCase, former }));
        Assert.AreEqual(3, result.Applied);

        Assert.IsFalse(await ExistsAsync("SELECT EXISTS (SELECT 1 FROM mcm.inquiry WHERE id IN (@inquiry, @tip))", new { inquiry, tip }));
        Assert.IsFalse(await ExistsAsync("SELECT EXISTS (SELECT 1 FROM mcm.inquiry_intake_form WHERE inquiry_id = @inquiry) OR EXISTS (SELECT 1 FROM mcm.inquiry_intake_contact WHERE inquiry_id = @inquiry)", new { inquiry }));
        Assert.IsFalse(await ExistsAsync("SELECT EXISTS (SELECT 1 FROM mcm.person WHERE id IN (@caller, @tipCaller))", new { caller, tipCaller }));
        Assert.IsFalse(await ExistsAsync("SELECT EXISTS (SELECT 1 FROM mcm.document WHERE id IN (@file, @certificate))", new { file, certificate }));
        Assert.IsFalse(await ExistsAsync("SELECT EXISTS (SELECT 1 FROM mcm.person_training WHERE id = @training)", new { training }));
        Assert.IsTrue(await ExistsAsync("SELECT EXISTS (SELECT 1 FROM mcm.person WHERE id = @former)", new { former }), "The team member stays.");
        Assert.IsFalse(await ExistsAsync("""
            SELECT EXISTS (SELECT 1 FROM audit.change_log
                            WHERE concat(old_values, new_values) LIKE '%Kestrelmoor%'
                               OR concat(old_values, new_values) LIKE '%Wexley%' OR concat(old_values, new_values) LIKE '%Ostrander%'
                              )
            """, new { }));
        Assert.IsTrue(await ExistsAsync("""
            SELECT (SELECT count(*) FROM mcm.destruction WHERE approved_by = @director) = 3
               AND EXISTS (SELECT 1 FROM mcm.destruction WHERE approved_by = @director AND record_kind = 'tip' AND action = 'statistics' AND records = 1)
            """, new { director }));
        Assert.IsTrue(await ExistsAsync("""
            SELECT (SELECT first_broken_id IS NULL FROM audit.verify_chain('change')) AND (SELECT first_broken_id IS NULL FROM audit.verify_chain('access'))
            """, new { }), "AUD-3: both chains still verify.");

        // RET-9: the tip still counts, as a count with no record behind it.
        var after = await report.PortalFetchAsync(new DateTime(year - 1, 1, 1), new DateTime(year + 1, 12, 31), true, false);
        static string TipRow(StatisticsReport r) => r.Tables.Single(t => t.Key == ReportTables.InquiriesByType).Rows.Single(x => x.Label.StartsWith("Tip", StringComparison.Ordinal)).Value;
        Assert.AreEqual(TipRow(before), TipRow(after));
        Assert.IsTrue(await ExistsAsync("""
            SELECT EXISTS (SELECT 1 FROM mcm.case_statistic_count n JOIN mcm.inquiry_type t ON t.id::text = n.key AND t.code = 'tip'
                            WHERE n.kind = 'inquiry_type' AND n.statistic_id IS NULL AND n.n = 1)
            """, new { }));
    }
}
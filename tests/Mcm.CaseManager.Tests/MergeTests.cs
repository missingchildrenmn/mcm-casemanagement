using Csla;
using Dapper;
using Mcm.CaseManager.Business.Audit;
using Mcm.CaseManager.Business.Cases;
using Mcm.CaseManager.Business.People;
using Mcm.CaseManager.Dal;
using static Mcm.CaseManager.Tests.PeopleTests;

namespace Mcm.CaseManager.Tests;

/// <summary>Merging two records of the same person (PER-6, LINK-3).</summary>
[TestClass]
public sealed class MergeTests
{
    private static string Unique(string stem) => stem + Guid.NewGuid().ToString("N")[..8];

    private static async Task<Guid> CaseWithAsync(Guid person, Guid lead, string role = ParticipantRoles.Subject, Guid? caseId = null)
    {
        var id = caseId ?? await TestData.CreateCaseAsync();
        if (caseId is null)
            await TestData.AssignAsync(id, lead, "edit", lead: true);
        await using var host = HostFor(await SignInAsync(lead));
        var p = await host.GetDataPortal<CaseParticipantEdit>().PortalCreateAsync(id);
        p.PersonId = person;
        p.Role = role;
        _ = await p.SaveAsync();
        return id;
    }

    private static async Task<T> ScalarAsync<T>(string sql, object args)
    {
        await using var conn = await TestDatabase.OpenAsync(TestDatabase.AppConnectionString);
        return (await conn.ExecuteScalarAsync<T>(sql, args))!;
    }

    [TestMethod]
    public async Task MergingMovesEverythingToTheKeptRecordAndLeavesATrail()
    {
        var director = await TestData.CreateUserAsync("director");
        var lead = await TestData.CreateUserAsync("case_worker");
        var family = Unique("Mergefam");
        var kept = await TestData.CreatePersonAsync("Rowan", family, birthYear: 2010, phones: ["651-555-0101"]);
        var merged = await TestData.CreatePersonAsync("Rowen", family, birthDate: new DateTime(2010, 4, 2), emails: [Unique("rowen") + "@example.test"]);
        var caseA = await CaseWithAsync(kept, lead);
        // The merged record is on the same case in the same part (a duplicate) and on a second case.
        await CaseWithAsync(merged, lead, caseId: caseA);
        var caseB = await CaseWithAsync(merged, lead);

        Guid candidate;
        await using (var host = HostFor(await SignInAsync(director)))
        {
            var preview = await host.GetDataPortal<MergePreview>().PortalFetchAsync(kept, merged);
            Assert.AreEqual(1, preview.PersonA.ContactMethods);
            Assert.AreEqual(2, preview.PersonB.Cases.Split(", ").Length, "The preview shows each record's cases.");
            candidate = preview.CandidateId ?? Guid.Empty;
            Assert.AreNotEqual(Guid.Empty, candidate, "The match check had already raised the pair (LINK-2).");

            await Assert.ThrowsExactlyAsync<DataPortalException>(async () =>
                await host.GetDataPortal<MergePeopleCommand>().PortalExecuteAsync(kept, merged, "  ", (Guid?)candidate));
            _ = await host.GetDataPortal<MergePeopleCommand>().PortalExecuteAsync(kept, merged, "Synthetic: same child, name misspelled", (Guid?)candidate);

            // The merged record is gone from view; an old link leads to the kept one.
            await Assert.ThrowsExactlyAsync<DataPortalException>(async () =>
                await host.GetDataPortal<PersonEdit>().PortalFetchAsync(merged));
            Assert.AreEqual(kept, (await host.GetDataPortal<MergedInto>().PortalFetchAsync(merged)).KeptId);

            var person = await host.GetDataPortal<PersonEdit>().PortalFetchAsync(kept);
            Assert.IsTrue(person.Aliases.Any(a => a.Name == "Rowen " + family), "The merged name is another name of the kept record.");
            Assert.AreEqual(new DateTime(2010, 4, 2), person.BirthDate, "The fuller birth date is kept.");

            // The history of the kept record shows the merge and the merged record's own changes.
            var history = await host.GetDataPortal<RecordHistory>().PortalFetchAsync(HistoryKinds.Person, kept);
            Assert.IsTrue(history.Any(h => h.What.Contains("merge", StringComparison.OrdinalIgnoreCase)));
            Assert.IsTrue(history.Any(h => h.What == "Added person (on the merged record)" && h.Field == "Given name" && h.NewValue == "Rowen"),
                "The merged record's own changes are marked as such.");
            Assert.IsTrue(history.Any(h => h.What == "Added person" && h.Field == "Given name" && h.NewValue == "Rowan"));

            // A second merge of the same record is refused.
            var other = await TestData.CreatePersonAsync("Rowan", Unique("Other"));
            await Assert.ThrowsExactlyAsync<DataPortalException>(async () =>
                await host.GetDataPortal<MergePeopleCommand>().PortalExecuteAsync(other, merged, "Synthetic", (Guid?)null));
        }

        Assert.AreEqual(2, await ScalarAsync<int>("SELECT count(*) FROM mcm.contact_method WHERE person_id = @kept", new { kept }));
        Assert.AreEqual(0, await ScalarAsync<int>("SELECT count(*) FROM mcm.contact_method WHERE person_id = @merged", new { merged }));
        Assert.AreEqual(1, await ScalarAsync<int>("SELECT count(*) FROM mcm.case_participant WHERE case_id = @caseA AND person_id = @kept", new { caseA, kept }),
            "The duplicate part on a case collapses into one.");
        Assert.AreEqual(1, await ScalarAsync<int>("SELECT count(*) FROM mcm.case_participant WHERE case_id = @caseB AND person_id = @kept", new { caseB, kept }));
        Assert.AreEqual("same_person", await ScalarAsync<string>("SELECT status FROM mcm.match_candidate WHERE id = @candidate", new { candidate }));
        Assert.AreEqual(0, await ScalarAsync<int>("SELECT count(*) FROM mcm.alert WHERE record_id = @candidate AND read_at IS NULL", new { candidate }));
        Assert.AreEqual(1, await ScalarAsync<int>(
            "SELECT count(*) FROM mcm.person_merge WHERE kept_person_id = @kept AND merged_person_id = @merged AND match_candidate_id = @candidate AND merged_by = @director",
            new { kept, merged, candidate, director }));
        Assert.AreEqual(1, await ScalarAsync<int>(
            "SELECT count(*) FROM audit.access_log WHERE user_id = @director AND detail = 'merge' AND @kept = ANY(record_ids) AND @merged = ANY(record_ids)",
            new { director, kept, merged }), "The preview is access-logged.");
    }

    [TestMethod]
    public async Task WorkContactsMoveAndDuplicateRowsKeepWhatTheyAdd()
    {
        var director = await TestData.CreateUserAsync("director");
        var lead = await TestData.CreateUserAsync("case_worker");
        var kept = await TestData.CreatePersonAsync("Officer", Unique("Kept"));
        var merged = await TestData.CreatePersonAsync("Officer", Unique("Merged"));
        var caseId = await CaseWithAsync(kept, lead, ParticipantRoles.LawEnforcement);
        await CaseWithAsync(merged, lead, ParticipantRoles.LawEnforcement, caseId);
        var unrelated = await TestData.CreatePersonAsync("Someone", Unique("Else"));
        await using (var s = await TestDatabase.SessionsFor(null).BeginAsync())
        {
            // The merged record works somewhere, with a work phone, and is the case's tip contact.
            var org = await s.Connection.ExecuteScalarAsync<Guid>(s.Command(
                "INSERT INTO mcm.organization (name, kind) VALUES (@name, 'law_enforcement') RETURNING id", new { name = Unique("Synthetic PD ") }));
            var link = await s.Connection.ExecuteScalarAsync<Guid>(s.Command(
                "INSERT INTO mcm.person_organization (person_id, organization_id) VALUES (@merged, @org) RETURNING id", new { merged, org }));
            await s.Connection.ExecuteAsync(s.Command(
                "INSERT INTO mcm.contact_method (person_id, kind, value, person_organization_id) VALUES (@merged, 'phone', '651-555-0199', @link)",
                new { merged, link }));
            await s.Connection.ExecuteAsync(s.Command(
                "UPDATE mcm.case_participant SET is_tip_contact = true, notes = 'Synthetic: desk sergeant' WHERE person_id = @merged",
                new { merged }));
            // A waiting pair between the merged record and someone else, with an alert.
            var pair = await s.Connection.ExecuteScalarAsync<Guid>(s.Command(
                "INSERT INTO mcm.match_candidate (person_a, person_b, score, name_similarity, matched_on) VALUES (least(@merged, @unrelated), greatest(@merged, @unrelated), 1, 1, '{}') RETURNING id",
                new { merged, unrelated }));
            await s.Connection.ExecuteAsync(s.Command(
                "INSERT INTO mcm.alert (user_id, kind, record_type, record_id) VALUES (@director, 'possible_match', 'match_candidate', @pair)",
                new { director, pair }));
            await s.CommitAsync();
        }

        await using (var host = HostFor(await SignInAsync(director)))
            _ = await host.GetDataPortal<MergePeopleCommand>().PortalExecuteAsync(kept, merged, "Synthetic: same officer", (Guid?)null);

        Assert.AreEqual(1, await ScalarAsync<int>(
            "SELECT count(*) FROM mcm.contact_method c JOIN mcm.person_organization o ON o.id = c.person_organization_id WHERE c.person_id = @kept AND o.person_id = @kept",
            new { kept }), "The work phone moves with its organization connection.");
        Assert.IsTrue(await ScalarAsync<bool>(
            "SELECT is_tip_contact AND notes LIKE '%desk sergeant%' FROM mcm.case_participant WHERE case_id = @caseId AND person_id = @kept",
            new { caseId, kept }), "The duplicate part keeps what the merged row added.");
        Assert.AreEqual(0, await ScalarAsync<int>(
            "SELECT count(*) FROM mcm.alert WHERE user_id = @director AND kind = 'possible_match' AND read_at IS NULL AND record_id IN (SELECT id FROM mcm.match_candidate WHERE @merged IN (person_a, person_b))",
            new { director, merged }), "Alerts for the merged record's other waiting pairs are settled.");
    }

    [TestMethod]
    public async Task OnlyDirectorsMergeAndNeverTheirOwnOrTwoUsersRecords()
    {
        var director = await TestData.CreateUserAsync("director");
        var worker = await TestData.CreateUserAsync("case_worker");
        var a = await TestData.CreatePersonAsync("Sasha", Unique("Rules"));
        var b = await TestData.CreatePersonAsync("Sasha", Unique("Rules"));

        await using (var host = HostFor(await SignInAsync(worker)))
        {
            await Assert.ThrowsExactlyAsync<Csla.Security.SecurityException>(async () =>
                await host.GetDataPortal<MergePreview>().PortalFetchAsync(a, b));
            await Assert.ThrowsExactlyAsync<Csla.Security.SecurityException>(async () =>
                await host.GetDataPortal<MergePeopleCommand>().PortalExecuteAsync(a, b, "Synthetic", (Guid?)null));
        }

        // Both records belong to app users: refused, and nothing changes.
        var userA = await TestData.CreateUserAsync("case_worker");
        var userB = await TestData.CreateUserAsync("case_worker");
        await using (var s = await TestDatabase.SessionsFor(null).BeginAsync())
        {
            await s.Connection.ExecuteAsync(s.Command("UPDATE mcm.app_user SET person_id = @a WHERE id = @userA", new { a, userA }));
            await s.Connection.ExecuteAsync(s.Command("UPDATE mcm.app_user SET person_id = @b WHERE id = @userB", new { b, userB }));
            await s.CommitAsync();
        }
        await using (var host = HostFor(await SignInAsync(director)))
        {
            var ex = await Assert.ThrowsExactlyAsync<DataPortalException>(async () =>
                await host.GetDataPortal<MergePeopleCommand>().PortalExecuteAsync(a, b, "Synthetic", (Guid?)null));
            Assert.IsInstanceOfType<ChangeRefusedException>(ex.BusinessException);
        }
        Assert.IsNull(await ScalarAsync<Guid?>("SELECT merged_into FROM mcm.person WHERE id = @b", new { b }));

        // A Director's own record is never one of the two.
        var own = await TestData.CreatePersonAsync("Sasha", Unique("Own"));
        await using (var s = await TestDatabase.SessionsFor(null).BeginAsync())
        {
            await s.Connection.ExecuteAsync(s.Command("UPDATE mcm.app_user SET person_id = @own WHERE id = @director", new { own, director }));
            await s.CommitAsync();
        }
        var stranger = await TestData.CreatePersonAsync("Sasha", Unique("Stranger"));
        await using (var host = HostFor(await SignInAsync(director)))
        {
            await Assert.ThrowsExactlyAsync<DataPortalException>(async () =>
                await host.GetDataPortal<MergePreview>().PortalFetchAsync(own, stranger));
            await Assert.ThrowsExactlyAsync<DataPortalException>(async () =>
                await host.GetDataPortal<MergePeopleCommand>().PortalExecuteAsync(stranger, own, "Synthetic", (Guid?)null));
        }
        Assert.IsNull(await ScalarAsync<Guid?>("SELECT merged_into FROM mcm.person WHERE id = @own", new { own }));

        // A record on a case the Director can't see (here one they take part in, TEAM-11) isn't theirs to merge.
        var subject = await TestData.CreatePersonAsync("Sasha", Unique("Hidden"));
        var duplicate = await TestData.CreatePersonAsync("Sasha", Unique("Hidden"));
        var hiddenCase = await CaseWithAsync(subject, await TestData.CreateUserAsync("case_worker"));
        await using (var s = await TestDatabase.SessionsFor(null).BeginAsync())
        {
            await s.Connection.ExecuteAsync(s.Command(
                "INSERT INTO mcm.case_participant (case_id, person_id, role) VALUES (@hiddenCase, @own, 'reporting_party')", new { hiddenCase, own }));
            await s.CommitAsync();
        }
        await using (var host = HostFor(await SignInAsync(director)))
        {
            await Assert.ThrowsExactlyAsync<DataPortalException>(async () =>
                await host.GetDataPortal<MergePreview>().PortalFetchAsync(subject, duplicate));
            await Assert.ThrowsExactlyAsync<DataPortalException>(async () =>
                await host.GetDataPortal<MergePeopleCommand>().PortalExecuteAsync(duplicate, subject, "Synthetic", (Guid?)null));
        }
        Assert.IsNull(await ScalarAsync<Guid?>("SELECT merged_into FROM mcm.person WHERE id = @subject", new { subject }));
    }
}

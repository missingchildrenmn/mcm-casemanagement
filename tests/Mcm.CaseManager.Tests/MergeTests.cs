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
            Assert.IsTrue(history.Any(h => h.What == "Added person" && h.Field == "Given name" && h.NewValue == "Rowen"));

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
    }
}

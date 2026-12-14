using Csla;
using Dapper;
using Mcm.CaseManager.Business.Audit;
using Mcm.CaseManager.Business.Cases;
using Mcm.CaseManager.Business.People;
using Mcm.CaseManager.Dal;
using static Mcm.CaseManager.Tests.PeopleTests;

namespace Mcm.CaseManager.Tests;

/// <summary>Outside records on a PEP's file (PEP-3, PEP-4, PEP-14).</summary>
[TestClass]
public sealed class PepRecordTests
{
    private static string Unique(string stem) => stem + Guid.NewGuid().ToString("N")[..8];

    private static async Task<(Guid Director, Guid Lead, Guid Pep)> DesignatedAsync()
    {
        var director = await TestData.CreateUserAsync("director");
        var lead = await TestData.CreateUserAsync("case_worker");
        var pep = await TestData.CreatePersonAsync("Harper", Unique("Recordfam"));
        var caseId = await TestData.CreateCaseAsync();
        await TestData.AssignAsync(caseId, lead, "edit", lead: true);
        await using (var host = HostFor(await SignInAsync(lead)))
        {
            var p = await host.GetDataPortal<CaseParticipantEdit>().PortalCreateAsync(caseId);
            p.PersonId = pep;
            p.Role = ParticipantRoles.Other;
            _ = await p.SaveAsync();
        }
        await using (var host = HostFor(await SignInAsync(director)))
            _ = await host.GetDataPortal<PepDesignationCommand>().PortalExecuteAsync(pep, true, "Synthetic: earlier incident");
        return (director, lead, pep);
    }

    private static async Task<Guid> AddRecordAsync(Guid director, Guid pep, string kind, string? status, string visibility = PepRecordValues.Shared)
    {
        await using var host = HostFor(await SignInAsync(director));
        var r = await host.GetDataPortal<PepRecordEdit>().PortalCreateAsync(pep);
        r.Kind = kind;
        r.LegalStatus = status;
        r.Description = "Synthetic: a record in another county.";
        r.MatchedName = true;
        r.MatchConfidence = "likely";
        r.Source = "public_record";
        r.Visibility = visibility;
        r = await r.SaveAsync();
        return r.Id;
    }

    private static async Task<string[]> SeenKindsAsync(Guid user, Guid pep)
    {
        await using var host = HostFor(await SignInAsync(user));
        var list = await host.GetDataPortal<PepRecordList>().PortalFetchAsync(pep);
        return [.. list.Select(r => r.Kind + "/" + r.LegalStatus)];
    }

    [TestMethod]
    public async Task AnAllegationAlwaysSaysWhereItStands()
    {
        var (director, _, pep) = await DesignatedAsync();
        await using (var host = HostFor(await SignInAsync(director)))
        {
            var r = await host.GetDataPortal<PepRecordEdit>().PortalCreateAsync(pep);
            r.Kind = "allegation";
            r.Description = "Synthetic: reported by a neighbor.";
            r.MatchedName = true;
            r.MatchConfidence = "possible";
            r.Source = "family_report";
            Assert.IsFalse(r.IsSavable, "PEP-4: no legal status, no save.");
            r.LegalStatus = "alleged";
            Assert.IsTrue(r.IsSavable);
        }
        var charge = await AddRecordAsync(director, pep, "charge", "dismissed");
        CollectionAssert.Contains(await SeenKindsAsync(director, pep), "charge/dismissed");

        // Corrected to another kind, it keeps no legal status.
        await using (var host = HostFor(await SignInAsync(director)))
        {
            var r = await host.GetDataPortal<PepRecordEdit>().PortalFetchAsync(charge);
            r.Kind = "protection_order";
            _ = await r.SaveAsync();
        }
        CollectionAssert.Contains(await SeenKindsAsync(director, pep), "protection_order/");
    }

    [TestMethod]
    public async Task SharedRecordsAreForTheFilesReadersAndTheRestForDirectors()
    {
        var (director, lead, pep) = await DesignatedAsync();
        var shared = await AddRecordAsync(director, pep, "protection_order", null);
        var directorsOnly = await AddRecordAsync(director, pep, "conviction", null, PepRecordValues.DirectorsOnly);

        CollectionAssert.AreEquivalent(new[] { "protection_order/", "conviction/" }, await SeenKindsAsync(director, pep));
        CollectionAssert.AreEquivalent(new[] { "protection_order/" }, await SeenKindsAsync(lead, pep));

        await using (var host = HostFor(await SignInAsync(lead)))
        {
            await Assert.ThrowsExactlyAsync<DataPortalException>(async () =>
                await host.GetDataPortal<PepRecordEdit>().PortalFetchAsync(directorsOnly));
            var r = await host.GetDataPortal<PepRecordEdit>().PortalFetchAsync(shared);
            Assert.IsFalse(r.CanChange, "Workers read; Directors record and correct.");
            await Assert.ThrowsExactlyAsync<Csla.Security.SecurityException>(async () =>
                await host.GetDataPortal<PepRecordEdit>().PortalCreateAsync(pep));
        }

        // Files follow their record (PEP-3).
        await using var conn = await TestDatabase.OpenAsync(TestDatabase.AppConnectionString);
        Assert.IsTrue(await conn.ExecuteScalarAsync<bool>("SELECT mcm.can_see_team_record(@lead, 'pep_record', @shared)", new { lead, shared }));
        Assert.IsFalse(await conn.ExecuteScalarAsync<bool>("SELECT mcm.can_see_team_record(@lead, 'pep_record', @directorsOnly)", new { lead, directorsOnly }));
        Assert.IsFalse(await conn.ExecuteScalarAsync<bool>("SELECT mcm.can_edit_team_record(@lead, 'pep_record', @shared)", new { lead, shared }));
        Assert.IsTrue(await conn.ExecuteScalarAsync<bool>("SELECT mcm.can_edit_team_record(@director, 'pep_record', @shared)", new { director, shared }));
    }

    [TestMethod]
    public async Task AMergeSettlesPeopleNamedTwiceOrOnTheirOwnRecord()
    {
        var (director, _, pep) = await DesignatedAsync();
        var record = await AddRecordAsync(director, pep, "other", null);
        var b = await TestData.CreatePersonAsync("Kit", Unique("Dup"));
        var c = await TestData.CreatePersonAsync("Kit", Unique("Dup"));
        await using (var host = HostFor(await SignInAsync(director)))
        {
            var cmd = host.GetDataPortal<PepRecordPersonCommand>();
            _ = await cmd.PortalExecuteAsync(record, (Guid?)b, null, "witness");
            _ = await cmd.PortalExecuteAsync(record, (Guid?)c, null, "witness");
            // C is B: merged, B is on the record once.
            _ = await host.GetDataPortal<MergePeopleCommand>().PortalExecuteAsync(b, c, "Synthetic: same person", (Guid?)null);
            Assert.AreEqual(1, (await host.GetDataPortal<PepRecordEdit>().PortalFetchAsync(record)).People.Count);
            // B is the PEP: merged into the PEP, they are no longer "someone else" on the PEP's record.
            _ = await host.GetDataPortal<MergePeopleCommand>().PortalExecuteAsync(pep, b, "Synthetic: same person again", (Guid?)null);
            Assert.AreEqual(0, (await host.GetDataPortal<PepRecordEdit>().PortalFetchAsync(record)).People.Count);

            // A Director's history of the person shows the designation and the record.
            var history = await host.GetDataPortal<RecordHistory>()
                .PortalFetchAsync(HistoryKinds.Person, pep);
            Assert.IsTrue(history.Any(h => h.What.Contains("PEP designation", StringComparison.Ordinal)));
            Assert.IsTrue(history.Any(h => h.What.Contains("outside record", StringComparison.Ordinal)));
        }
    }

    [TestMethod]
    public async Task PeopleInvolvedAreRecordsOrNames()
    {
        var (director, lead, pep) = await DesignatedAsync();
        var record = await AddRecordAsync(director, pep, "missing_incident", null);
        var sibling = await TestData.CreatePersonAsync("Remy", Unique("Sib"));
        await using (var host = HostFor(await SignInAsync(director)))
        {
            var cmd = host.GetDataPortal<PepRecordPersonCommand>();
            _ = await cmd.PortalExecuteAsync(record, (Guid?)sibling, null, "sibling");
            var named = await cmd.PortalExecuteAsync(record, (Guid?)null, "Synthetic Name", "alleged victim");
            await Assert.ThrowsExactlyAsync<DataPortalException>(async () =>
                await cmd.PortalExecuteAsync(record, (Guid?)null, " ", null));
            await Assert.ThrowsExactlyAsync<DataPortalException>(async () =>
                await cmd.PortalExecuteAsync(record, (Guid?)sibling, null, "again"));
            await Assert.ThrowsExactlyAsync<DataPortalException>(async () =>
                await cmd.PortalExecuteAsync(record, (Guid?)pep, null, null));
            _ = await cmd.PortalExecuteAsync(record, named.InvolvedId!.Value);
            var r = await host.GetDataPortal<PepRecordEdit>().PortalFetchAsync(record);
            Assert.AreEqual(1, r.People.Count);
            Assert.AreEqual(sibling, r.People[0].PersonId);
            Assert.AreEqual("sibling", r.People[0].Role);
        }
        await using (var host = HostFor(await SignInAsync(lead)))
            await Assert.ThrowsExactlyAsync<Csla.Security.SecurityException>(async () =>
                await host.GetDataPortal<PepRecordPersonCommand>().PortalExecuteAsync(record, (Guid?)null, "Someone", null));
    }
}

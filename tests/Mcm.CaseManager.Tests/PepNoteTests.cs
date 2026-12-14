using Csla;
using Dapper;
using Mcm.CaseManager.Business.Audit;
using Mcm.CaseManager.Business.Cases;
using Mcm.CaseManager.Business.People;
using Mcm.CaseManager.Dal;
using static Mcm.CaseManager.Tests.PeopleTests;

namespace Mcm.CaseManager.Tests;

/// <summary>The Directors' own material on a PEP's file: notes and documents (PEP-12), the summary (PEP-13), PEP-14.</summary>
[TestClass]
public sealed class PepNoteTests
{
    private static string Unique(string stem) => stem + Guid.NewGuid().ToString("N")[..8];

    private static async Task<(Guid Director, Guid Lead, Guid Pep)> DesignatedAsync()
    {
        var director = await TestData.CreateUserAsync("director");
        var lead = await TestData.CreateUserAsync("case_worker");
        var pep = await TestData.CreatePersonAsync("Sloane", Unique("Notefam"));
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
            _ = await host.GetDataPortal<PepDesignationCommand>().PortalExecuteAsync(pep, true, "Synthetic: a pattern");
        return (director, lead, pep);
    }

    private static async Task<Guid> AddNoteAsync(Guid director, Guid pep, string title, string? visibility = null)
    {
        await using var host = HostFor(await SignInAsync(director));
        var n = await host.GetDataPortal<PepNoteEdit>().PortalCreateAsync(pep);
        Assert.AreEqual(PepNoteValues.DirectorsOnly, n.Visibility, "PEP-14: notes default to Directors only.");
        n.Title = title;
        n.Body = "Synthetic: a phone call from another agency.";
        if (visibility is not null)
            n.Visibility = visibility;
        n = await n.SaveAsync();
        return n.Id;
    }

    private static async Task<string[]> SeenTitlesAsync(Guid user, Guid pep)
    {
        await using var host = HostFor(await SignInAsync(user));
        return [.. (await host.GetDataPortal<PepNoteList>().PortalFetchAsync(pep)).Select(n => n.Title)];
    }

    [TestMethod]
    public async Task NotesAreForDirectorsUnlessShared()
    {
        var (director, lead, pep) = await DesignatedAsync();
        var hidden = await AddNoteAsync(director, pep, "Directors' note");
        var shared = await AddNoteAsync(director, pep, "Shared note", PepNoteValues.Shared);

        CollectionAssert.AreEquivalent(new[] { "Directors' note", "Shared note" }, await SeenTitlesAsync(director, pep));
        CollectionAssert.AreEquivalent(new[] { "Shared note" }, await SeenTitlesAsync(lead, pep));

        await using (var host = HostFor(await SignInAsync(lead)))
        {
            await Assert.ThrowsExactlyAsync<DataPortalException>(async () =>
                await host.GetDataPortal<PepNoteEdit>().PortalFetchAsync(hidden));
            var n = await host.GetDataPortal<PepNoteEdit>().PortalFetchAsync(shared);
            Assert.IsFalse(n.CanChange, "Workers read; Directors write.");
            await Assert.ThrowsExactlyAsync<Csla.Security.SecurityException>(async () =>
                await host.GetDataPortal<PepNoteEdit>().PortalCreateAsync(pep));
        }

        // A Director corrects a note; the edit is in the change log and the history (PEP-13).
        await using (var host = HostFor(await SignInAsync(director)))
        {
            var n = await host.GetDataPortal<PepNoteEdit>().PortalFetchAsync(hidden);
            n.Title = "Directors' note, corrected";
            _ = await n.SaveAsync();
            var history = await host.GetDataPortal<RecordHistory>().PortalFetchAsync(HistoryKinds.Person, pep);
            Assert.IsTrue(history.Any(h => h.What.Contains("note on the PEP file", StringComparison.Ordinal)));
        }

        // Documents follow their note (PEP-12).
        await using var conn = await TestDatabase.OpenAsync(TestDatabase.AppConnectionString);
        Assert.IsTrue(await conn.ExecuteScalarAsync<bool>("SELECT mcm.can_see_team_record(@lead, 'pep_note', @shared)", new { lead, shared }));
        Assert.IsFalse(await conn.ExecuteScalarAsync<bool>("SELECT mcm.can_see_team_record(@lead, 'pep_note', @hidden)", new { lead, hidden }));
        Assert.IsFalse(await conn.ExecuteScalarAsync<bool>("SELECT mcm.can_edit_team_record(@lead, 'pep_note', @shared)", new { lead, shared }));
        Assert.IsTrue(await conn.ExecuteScalarAsync<bool>("SELECT mcm.can_edit_team_record(@director, 'pep_note', @hidden)", new { director, hidden }));
    }

    [TestMethod]
    public async Task TheSummaryIsWrittenByDirectorsAndSharedOnlyWhenTheySaySo()
    {
        var (director, lead, pep) = await DesignatedAsync();
        await using (var host = HostFor(await SignInAsync(director)))
        {
            var s = await host.GetDataPortal<PepSummaryEdit>().PortalFetchAsync(pep);
            Assert.IsNull(s.Summary);
            Assert.IsTrue(s.CanChange);
            Assert.AreEqual(0, s.Version);
            s.Summary = "Synthetic: turns up near runaways in two counties.";
            s = await host.GetDataPortal<PepSummaryEdit>().UpdateAsync(s);
            Assert.AreNotEqual(0, s.Version);
        }

        // Directors only by default: the lead learns nothing of it.
        await using (var host = HostFor(await SignInAsync(lead)))
        {
            var s = await host.GetDataPortal<PepSummaryEdit>().PortalFetchAsync(pep);
            Assert.IsNull(s.Summary);
            Assert.IsFalse(s.CanChange);
            s.Summary = "Synthetic: a worker's try";
            await Assert.ThrowsExactlyAsync<Csla.Security.SecurityException>(async () =>
                await host.GetDataPortal<PepSummaryEdit>().UpdateAsync(s));
        }

        // Two Directors who opened it at once: the second save is refused, not lost.
        await using (var host = HostFor(await SignInAsync(director)))
        {
            var first = await host.GetDataPortal<PepSummaryEdit>().PortalFetchAsync(pep);
            var second = await host.GetDataPortal<PepSummaryEdit>().PortalFetchAsync(pep);
            first.Summary += " Shared with the leads.";
            first.Visibility = PepNoteValues.Shared;
            _ = await host.GetDataPortal<PepSummaryEdit>().UpdateAsync(first);
            second.Summary = "Synthetic: overwritten?";
            await Assert.ThrowsExactlyAsync<DataPortalException>(async () =>
                await host.GetDataPortal<PepSummaryEdit>().UpdateAsync(second));
        }

        await using (var host = HostFor(await SignInAsync(lead)))
            StringAssert.EndsWith((await host.GetDataPortal<PepSummaryEdit>().PortalFetchAsync(pep)).Summary, "Shared with the leads.");
    }

    [TestMethod]
    public async Task AMergeJoinsTwoSummariesAndKeepsTheMostPrivate()
    {
        var (director, lead, pep) = await DesignatedAsync();
        var duplicate = await TestData.CreatePersonAsync("Sloane", Unique("Dup"));
        await using (var host = HostFor(await SignInAsync(director)))
        {
            var s = await host.GetDataPortal<PepSummaryEdit>().PortalFetchAsync(pep);
            s.Summary = "Synthetic: the kept summary.";
            s.Visibility = PepNoteValues.Shared;
            _ = await host.GetDataPortal<PepSummaryEdit>().UpdateAsync(s);
        }
        // The duplicate record has a summary of its own (from an earlier designation).
        await using (var conn = await TestDatabase.OpenAsync(TestDatabase.AppConnectionString))
            await conn.ExecuteAsync("INSERT INTO mcm.pep_summary (person_id, summary, visibility) VALUES (@duplicate, 'Synthetic: the merged summary.', 'directors')",
                new { duplicate });

        await using (var host = HostFor(await SignInAsync(director)))
        {
            _ = await host.GetDataPortal<MergePeopleCommand>().PortalExecuteAsync(pep, duplicate, "Synthetic: same person", (Guid?)null);
            var s = await host.GetDataPortal<PepSummaryEdit>().PortalFetchAsync(pep);
            Assert.AreEqual("Synthetic: the kept summary.\n\nSynthetic: the merged summary.", s.Summary);
            Assert.AreEqual(PepNoteValues.DirectorsOnly, s.Visibility, "Directors only if either was.");
        }
        await using (var host = HostFor(await SignInAsync(lead)))
            Assert.IsNull((await host.GetDataPortal<PepSummaryEdit>().PortalFetchAsync(pep)).Summary);

        // Two summaries too long to join: the merge is refused, nothing is cut short.
        var another = await TestData.CreatePersonAsync("Sloane", Unique("Dup"));
        await using (var conn = await TestDatabase.OpenAsync(TestDatabase.AppConnectionString))
            await conn.ExecuteAsync("INSERT INTO mcm.pep_summary (person_id, summary) VALUES (@another, repeat('x', 9990))", new { another });
        await using (var host = HostFor(await SignInAsync(director)))
            await Assert.ThrowsExactlyAsync<DataPortalException>(async () =>
                await host.GetDataPortal<MergePeopleCommand>().PortalExecuteAsync(pep, another, "Synthetic: same person", (Guid?)null));
    }
}

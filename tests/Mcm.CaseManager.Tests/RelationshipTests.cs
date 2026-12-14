using Csla;
using Dapper;
using Mcm.CaseManager.Business.Cases;
using Mcm.CaseManager.Business.People;
using Mcm.CaseManager.Dal;
using static Mcm.CaseManager.Tests.PeopleTests;

namespace Mcm.CaseManager.Tests;

/// <summary>Relationships between people (PER-7) and the conflict-of-interest warning they feed (TEAM-7).</summary>
[TestClass]
public sealed class RelationshipTests
{
    private static string Unique(string stem) => stem + Guid.NewGuid().ToString("N")[..8];

    private static async Task<T> ScalarAsync<T>(string sql, object args)
    {
        await using var s = await TestDatabase.SessionsFor(null).BeginAsync();
        var value = await s.Connection.ExecuteScalarAsync<T>(s.Command(sql, args));
        await s.CommitAsync();
        return value!;
    }

    private static async Task ExecAsync(string sql, object args)
    {
        await using var s = await TestDatabase.SessionsFor(null).BeginAsync();
        await s.Connection.ExecuteAsync(s.Command(sql, args));
        await s.CommitAsync();
    }

    private static Task MakeTeamMemberAsync(Guid person) => ExecAsync("""
        INSERT INTO mcm.person_affiliation (person_id, affiliation_type_id, started_on)
        SELECT @person, id, DATE '2025-03-01' FROM mcm.affiliation_type WHERE name = 'Volunteer'
        """, new { person });

    [TestMethod]
    public async Task RelationshipsReadFromBothSidesAndAreRecordedOnce()
    {
        var worker = await TestData.CreateUserAsync("case_worker");
        var parent = await TestData.CreatePersonAsync("Sample", Unique("Parent"));
        var child = await TestData.CreatePersonAsync("Sample", Unique("Child"));
        var aunt = await TestData.CreatePersonAsync("Sample", Unique("Aunt"));
        await using var host = HostFor(await SignInAsync(worker));
        var command = host.GetDataPortal<RelationshipCommand>();

        // Chosen from the child's page: the child is the parent's child.
        var added = await command.PortalExecuteAsync(child, parent, Relations.ChildOf, "  Synthetic: lives with them  ");
        _ = await command.PortalExecuteAsync(aunt, child, Relations.Relative, (string?)null);
        Assert.IsTrue(await ScalarAsync<bool>(
            "SELECT person_a_id = @parent AND person_b_id = @child AND kind = 'parent' AND notes = 'Synthetic: lives with them' FROM mcm.person_relationship WHERE id = @id",
            new { parent, child, id = added.Id }), "Stored from the parent's side, notes trimmed.");

        var ofParent = await host.GetDataPortal<PersonRelationships>().PortalFetchAsync(parent);
        Assert.AreEqual("parent of", ofParent.Relationships.Single().Label);
        Assert.AreEqual(child, ofParent.Relationships.Single().OtherPersonId);
        var ofChild = await host.GetDataPortal<PersonRelationships>().PortalFetchAsync(child);
        CollectionAssert.AreEquivalent(new[] { "child of", "relative of" }, ofChild.Relationships.Select(r => r.Label).ToArray());

        // The same relationship again, from either side, is refused; so is a two-way one reversed,
        // and the opposite of a parent relationship.
        foreach (var (from, to, relation) in new[] { (parent, child, Relations.ParentOf), (child, parent, Relations.ChildOf), (child, aunt, Relations.Relative),
                     (parent, child, Relations.ChildOf) })
        {
            var ex = await Assert.ThrowsExactlyAsync<DataPortalException>(async () => await command.PortalExecuteAsync(from, to, relation, (string?)null));
            Assert.IsInstanceOfType<ChangeRefusedException>(ex.BusinessException);
        }
        // Another kind between the same two people is a different relationship.
        _ = await command.PortalExecuteAsync(child, parent, Relations.WardOf, (string?)null);
        // Nobody is related to themselves, "other" needs a note, and the kind must be known.
        foreach (var (to, relation) in new[] { (child, Relations.Sibling), (aunt, Relations.Other), (aunt, "cousin") })
            await Assert.ThrowsExactlyAsync<DataPortalException>(async () => await command.PortalExecuteAsync(child, to, relation, (string?)null));

        // The view names everyone it shows, so it is in each of their access reports.
        Assert.IsTrue(await ScalarAsync<bool>("""
            SELECT EXISTS (SELECT 1 FROM audit.access_log WHERE user_id = @worker AND action = 'view' AND detail = 'relationships'
                            AND record_ids @> ARRAY[@child, @parent, @aunt]::uuid[])
            """, new { worker, child, parent, aunt }));

        // Removing from either side's page.
        _ = await command.PortalExecuteAsync(parent, added.Id);
        Assert.AreEqual(2, (await host.GetDataPortal<PersonRelationships>().PortalFetchAsync(child)).Relationships.Count);
        var gone = await Assert.ThrowsExactlyAsync<DataPortalException>(async () => await command.PortalExecuteAsync(parent, added.Id));
        Assert.IsInstanceOfType<RecordNotFoundException>(gone.BusinessException);
        Assert.IsTrue(await ScalarAsync<bool>(
            "SELECT EXISTS (SELECT 1 FROM audit.change_log WHERE table_name = 'mcm.person_relationship' AND record_id = @id AND operation = 'delete')",
            new { id = added.Id }));
    }

    [TestMethod]
    public async Task ARelationshipWithATeamMemberIsForDirectorsAndWarnsWhenAssigning()
    {
        var director = await TestData.CreateUserAsync("director");
        var worker = await TestData.CreateUserAsync("case_worker");
        var volunteer = await TestData.CreateUserAsync("case_worker");
        var volunteerPerson = await TestData.CreatePersonAsync("Sample", Unique("Volunteer"));
        await ExecAsync("UPDATE mcm.app_user SET person_id = @volunteerPerson WHERE id = @volunteer", new { volunteerPerson, volunteer });
        await MakeTeamMemberAsync(volunteerPerson);
        var subject = await TestData.CreatePersonAsync("Sample", Unique("Subject"));
        var caseId = await TestData.CreateCaseAsync();
        await TestData.AssignAsync(caseId, worker, "edit", lead: true);

        // A case worker can't record or see a relationship with one of MCM's own people (TEAM-9).
        await using (var host = HostFor(await SignInAsync(worker)))
        {
            var ex = await Assert.ThrowsExactlyAsync<DataPortalException>(async () =>
                await host.GetDataPortal<RelationshipCommand>().PortalExecuteAsync(subject, volunteerPerson, Relations.Sibling, (string?)null));
            Assert.IsInstanceOfType<RecordNotFoundException>(ex.BusinessException);
            var p = await host.GetDataPortal<CaseParticipantEdit>().PortalCreateAsync(caseId);
            p.PersonId = subject;
            p.Role = ParticipantRoles.Subject;
            _ = await p.SaveAsync();
        }
        await using (var host = HostFor(await SignInAsync(director)))
        {
            _ = await host.GetDataPortal<RelationshipCommand>().PortalExecuteAsync(subject, volunteerPerson, Relations.Sibling, "Synthetic: half-sibling");
            Assert.AreEqual("sibling of", (await host.GetDataPortal<PersonRelationships>().PortalFetchAsync(volunteerPerson)).Relationships.Single().Label);

            // TEAM-7: the Director is warned when assigning the volunteer, and can still assign.
            var candidates = await host.GetDataPortal<AssignmentCandidateList>().PortalFetchAsync(caseId);
            var warnings = candidates.Single(x => x.UserId == volunteer).Warnings;
            StringAssert.Contains(warnings, "Related to someone in this case: sibling of Sample Subject");
            Assert.IsFalse(candidates.Single(x => x.UserId == worker).Warnings.Contains("Related to", StringComparison.Ordinal));
        }
        Assert.IsTrue(await ScalarAsync<bool>("""
            SELECT EXISTS (SELECT 1 FROM audit.access_log WHERE user_id = @director AND action = 'view' AND case_id = @caseId
                            AND detail = 'assignment choices (relationships with participants)' AND record_ids = ARRAY[@subject]::uuid[])
            """, new { director, caseId, subject }), "The participant a warning names is logged.");
        await using (var host = HostFor(await SignInAsync(worker)))
            Assert.IsEmpty((await host.GetDataPortal<PersonRelationships>().PortalFetchAsync(subject)).Relationships,
                "The worker sees the subject but not their relationship with a team member.");

        // The volunteer never sees relationships on their own record (TEAM-11).
        await using (var host = HostFor(await SignInAsync(volunteer)))
        {
            // A case worker holds the intake role too, but not for their own record.
            await Assert.ThrowsExactlyAsync<DataPortalException>(async () =>
                await host.GetDataPortal<PersonRelationships>().PortalFetchAsync(volunteerPerson));
        }
    }

    [TestMethod]
    public async Task MergingKeepsOneOfEachRelationship()
    {
        var director = await TestData.CreateUserAsync("director");
        var kept = await TestData.CreatePersonAsync("Sample", Unique("Kept"));
        var merged = await TestData.CreatePersonAsync("Sample", Unique("Merged"));
        var sibling = await TestData.CreatePersonAsync("Sample", Unique("Sibling"));
        var parent = await TestData.CreatePersonAsync("Sample", Unique("Parent"));
        await using var host = HostFor(await SignInAsync(director));
        var command = host.GetDataPortal<RelationshipCommand>();
        var keptSibling = await command.PortalExecuteAsync(kept, sibling, Relations.Sibling, "Synthetic: older");
        _ = await command.PortalExecuteAsync(sibling, merged, Relations.Sibling, "Synthetic: same school");
        _ = await command.PortalExecuteAsync(kept, merged, Relations.Relative, (string?)null);
        var parentOfMerged = await command.PortalExecuteAsync(parent, merged, Relations.ParentOf, (string?)null);
        // Opposite ways round: the kept record's direction wins, so the merge can't contradict it.
        var grandparent = await TestData.CreatePersonAsync("Sample", Unique("Grandparent"));
        var keptChildOf = await command.PortalExecuteAsync(kept, grandparent, Relations.ChildOf, (string?)null);
        _ = await command.PortalExecuteAsync(merged, grandparent, Relations.ParentOf, "Synthetic: entered the wrong way round");

        _ = await host.GetDataPortal<MergePeopleCommand>().PortalExecuteAsync(kept, merged, "Synthetic: same child", (Guid?)null);

        var rows = (await host.GetDataPortal<PersonRelationships>().PortalFetchAsync(kept)).Relationships;
        CollectionAssert.AreEquivalent(new[] { "sibling of", "child of", "child of" }, rows.Select(r => r.Label).ToArray());
        Assert.AreEqual(keptChildOf.Id, rows.Single(r => r.OtherPersonId == grandparent).Id);
        Assert.AreEqual("Synthetic: entered the wrong way round", rows.Single(r => r.OtherPersonId == grandparent).Notes);
        Assert.AreEqual(keptSibling.Id, rows.Single(r => r.Label == "sibling of").Id, "The kept record's row stays.");
        Assert.AreEqual("Synthetic: older\n\nSynthetic: same school", rows.Single(r => r.Label == "sibling of").Notes);
        Assert.AreEqual(parentOfMerged.Id, rows.Single(r => r.OtherPersonId == parent).Id, "A relationship only the merged record had moves.");
        Assert.AreEqual(0, await ScalarAsync<int>(
            "SELECT count(*) FROM mcm.person_relationship WHERE @merged IN (person_a_id, person_b_id)", new { merged }));
    }

    [TestMethod]
    public async Task ADirectorCantMergeARecordRelatedToTheirOwn()
    {
        var director = await TestData.CreateUserAsync("director");
        var otherDirector = await TestData.CreateUserAsync("director");
        var own = await TestData.CreatePersonAsync("Sample", Unique("Director"));
        await ExecAsync("UPDATE mcm.app_user SET person_id = @own WHERE id = @director", new { own, director });
        var kept = await TestData.CreatePersonAsync("Sample", Unique("Kept"));
        var merged = await TestData.CreatePersonAsync("Sample", Unique("Merged"));
        await using (var host = HostFor(await SignInAsync(otherDirector)))
            _ = await host.GetDataPortal<RelationshipCommand>().PortalExecuteAsync(merged, own, Relations.Relative, (string?)null);

        // TEAM-11: the merge would rewrite a relationship on the Director's own record.
        await using (var host = HostFor(await SignInAsync(director)))
            await Assert.ThrowsExactlyAsync<DataPortalException>(async () =>
                await host.GetDataPortal<MergePeopleCommand>().PortalExecuteAsync(kept, merged, "Synthetic: same child", (Guid?)null));
        Assert.AreEqual(0, await ScalarAsync<int>("SELECT count(*) FROM mcm.person WHERE id = @merged AND merged_into IS NOT NULL", new { merged }));
        await using (var host = HostFor(await SignInAsync(otherDirector)))
            _ = await host.GetDataPortal<MergePeopleCommand>().PortalExecuteAsync(kept, merged, "Synthetic: same child", (Guid?)null);
        Assert.AreEqual(1, await ScalarAsync<int>(
            "SELECT count(*) FROM mcm.person_relationship WHERE @kept IN (person_a_id, person_b_id) AND @own IN (person_a_id, person_b_id)",
            new { kept, own }));
    }
}

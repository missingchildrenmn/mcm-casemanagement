using Csla;
using Csla.Testing;
using Dapper;
using Mcm.CaseManager.Business.Cases;
using Mcm.CaseManager.Business.Documents;
using Mcm.CaseManager.Dal;
using static Mcm.CaseManager.Tests.PeopleTests;

namespace Mcm.CaseManager.Tests;

/// <summary>
/// Background findings on a case participant (BGC-1 to BGC-6): recorded with what they matched on
/// and how sure the match is, seen only with the case, with copies of the records as files.
/// </summary>
[TestClass]
public sealed class FindingTests
{
    private static string Unique(string stem) => stem + Guid.NewGuid().ToString("N")[..8];

    /// <summary>A case with one participant; the editor leads it.</summary>
    private static async Task<(Guid CaseId, Guid ParticipantId)> CaseWithParticipantAsync(Guid editor)
    {
        var caseId = await TestData.CreateCaseAsync();
        await TestData.AssignAsync(caseId, editor, "edit", lead: true);
        var person = await TestData.CreatePersonAsync("Sample", Unique("Checked"));
        await using var host = HostFor(await SignInAsync(editor));
        var p = await host.GetDataPortal<CaseParticipantEdit>().PortalCreateAsync(caseId);
        p.PersonId = person;
        p.Role = ParticipantRoles.Other;
        p = await p.SaveAsync();
        return (caseId, p.Id);
    }

    private static async Task<FindingEdit> RecordAsync(CslaTestHost host, Guid caseId, Guid participantId, string confidence = "possible")
    {
        var f = await host.GetDataPortal<FindingEdit>().PortalCreateAsync(caseId, participantId);
        Assert.IsFalse(f.IsValid, "A new finding needs its source, kind, match and confidence.");
        f.Source = "Synthetic county court records";
        f.RecordType = "protection_order";
        f.Jurisdiction = "Example County";
        f.RecordNumber = "SYN-0001";
        f.RecordDate = new DateTime(2025, 6, 1);
        f.Disposition = "Expired";
        Assert.IsFalse(f.IsValid, "It says what it matched on (BGC-2).");
        f.MatchedName = true;
        f.MatchConfidence = confidence;
        Assert.IsTrue(f.IsSavable);
        return await f.SaveAsync();
    }

    [TestMethod]
    public async Task AFindingIsRecordedCorrectedAndListedWithItsMatch()
    {
        var editor = await TestData.CreateUserAsync("case_worker");
        var (caseId, participantId) = await CaseWithParticipantAsync(editor);
        await using var host = HostFor(await SignInAsync(editor));

        var f = await RecordAsync(host, caseId, participantId);
        f = await host.GetDataPortal<FindingEdit>().PortalFetchAsync(f.Id);
        Assert.AreEqual(editor.ToString(), f.CheckedBy, "Who checked is whoever recorded it, by default.");
        Assert.IsTrue(f.MatchedName);
        Assert.IsFalse(f.MatchedDateOfBirth);
        Assert.IsTrue(f.CanChange);

        f.MatchedDateOfBirth = true;
        f.MatchConfidence = "confirmed";
        f = await f.SaveAsync();

        var list = await host.GetDataPortal<ParticipantFindings>().PortalFetchAsync(caseId, participantId);
        Assert.IsTrue(list.CanEdit);
        var item = list.Findings.Single();
        Assert.AreEqual("name, date of birth", item.MatchedOn);
        Assert.IsFalse(item.IsUnconfirmed);
        Assert.AreEqual("Expired", item.Disposition);

        // The view of the list is in the access log, with the case.
        await using var conn = await TestDatabase.OpenAsync(TestDatabase.AppConnectionString);
        var logged = await conn.ExecuteScalarAsync<long>(
            "SELECT count(*) FROM audit.access_log WHERE user_id = @editor AND record_type = 'finding' AND case_id = @caseId AND @id = ANY(record_ids)",
            new { editor, caseId, id = f.Id });
        Assert.IsGreaterThanOrEqualTo(2L, logged);

        // The case timeline shows it as a possible match until it is confirmed.
        var timeline = await host.GetDataPortal<CaseTimeline>().PortalFetchAsync(caseId);
        var entry = timeline.Entries.Single(e => e.Kind == CaseTimelineKinds.Finding);
        Assert.AreEqual("Background finding: protection order", entry.Title);
        Assert.AreEqual("Confirmed match", entry.Detail);
    }

    [TestMethod]
    public async Task FindingsAreSeenOnlyWithTheCase()
    {
        var editor = await TestData.CreateUserAsync("case_worker");
        var reader = await TestData.CreateUserAsync("case_worker");
        var outsider = await TestData.CreateUserAsync("case_worker");
        var (caseId, participantId) = await CaseWithParticipantAsync(editor);
        await TestData.AssignAsync(caseId, reader, "read");

        Guid findingId;
        await using (var host = HostFor(await SignInAsync(editor)))
            findingId = (await RecordAsync(host, caseId, participantId)).Id;

        await using (var host = HostFor(await SignInAsync(reader)))
        {
            var f = await host.GetDataPortal<FindingEdit>().PortalFetchAsync(findingId);
            Assert.IsFalse(f.CanChange, "Read access sees it but can't change it.");
            f.Notes = "Synthetic change";
            await Assert.ThrowsExactlyAsync<DataPortalException>(async () => await f.SaveAsync());
            await Assert.ThrowsExactlyAsync<DataPortalException>(async () =>
                await host.GetDataPortal<FindingEdit>().PortalCreateAsync(caseId, participantId));
            var list = await host.GetDataPortal<ParticipantFindings>().PortalFetchAsync(caseId, participantId);
            Assert.IsFalse(list.CanEdit);
            Assert.HasCount(1, list.Findings);
        }

        await using (var host = HostFor(await SignInAsync(outsider)))
        {
            await Assert.ThrowsExactlyAsync<DataPortalException>(async () =>
                await host.GetDataPortal<FindingEdit>().PortalFetchAsync(findingId));
            await Assert.ThrowsExactlyAsync<DataPortalException>(async () =>
                await host.GetDataPortal<ParticipantFindings>().PortalFetchAsync(caseId, participantId));
        }

        // Intake sees a finding on a case it can see (BGC-3), and nothing else.
        var intake = await TestData.CreateUserAsync("intake");
        await using (var host = HostFor(await SignInAsync(intake)))
            await Assert.ThrowsExactlyAsync<DataPortalException>(async () =>
                await host.GetDataPortal<FindingEdit>().PortalFetchAsync(findingId));
        await TestData.AssignAsync(caseId, intake, "read");
        await using (var host = HostFor(await SignInAsync(intake)))
        {
            var f = await host.GetDataPortal<FindingEdit>().PortalFetchAsync(findingId);
            Assert.IsFalse(f.CanChange);
            var timeline = await host.GetDataPortal<CaseTimeline>().PortalFetchAsync(caseId);
            Assert.AreEqual("Possible match only", timeline.Entries.Single(e => e.Kind == CaseTimelineKinds.Finding).Detail,
                "An unconfirmed finding says so wherever it appears (BGC-2).");
        }
    }

    [TestMethod]
    public async Task CopiesAreFilesOnTheFindingAndFindingsAreKept()
    {
        var editor = await TestData.CreateUserAsync("case_worker");
        var (caseId, participantId) = await CaseWithParticipantAsync(editor);
        await using var host = HostFor(await SignInAsync(editor));
        var f = await RecordAsync(host, caseId, participantId);

        var document = await host.GetDataPortal<DocumentEdit>().PortalCreateAsync(RecordRef.Finding, f.Id);
        var token = Guid.NewGuid();
        document.AttachFile(token, "court record.pdf", 3);
        document.Description = "Synthetic court record";
        Uploads.Register(token, editor, new MemoryStream([1, 2, 3]), 3);
        document = await document.SaveAsync();
        var files = await host.GetDataPortal<DocumentList>().PortalFetchAsync(RecordRef.Finding, f.Id);
        Assert.HasCount(1, files);
        f = await host.GetDataPortal<FindingEdit>().PortalFetchAsync(f.Id);
        Assert.AreEqual(1, f.FileCount);

        // A participant with findings stays on the case (BGC-6), and the app can't delete a finding.
        await Assert.ThrowsExactlyAsync<DataPortalException>(async () =>
            await host.GetDataPortal<RemoveCaseParticipantCommand>().PortalExecuteAsync(caseId, participantId));
        await using var conn = await TestDatabase.OpenAsync(TestDatabase.AppConnectionString);
        await Assert.ThrowsExactlyAsync<Npgsql.PostgresException>(async () =>
            await conn.ExecuteAsync("DELETE FROM mcm.background_finding WHERE id = @id", new { id = f.Id }));
    }

    [TestMethod]
    public async Task TheDataLayerRefusesBadFindings()
    {
        var editor = await TestData.CreateUserAsync("case_worker");
        var (caseId, participantId) = await CaseWithParticipantAsync(editor);
        var (otherCase, _) = await CaseWithParticipantAsync(editor);
        await using var host = HostFor(await SignInAsync(editor));

        // A participation that isn't on the case.
        await Assert.ThrowsExactlyAsync<DataPortalException>(async () =>
            await host.GetDataPortal<FindingEdit>().PortalCreateAsync(otherCase, participantId));

        var f = await host.GetDataPortal<FindingEdit>().PortalCreateAsync(caseId, participantId);
        f.Source = "Synthetic registry";
        f.RecordType = "registry_entry";
        f.MatchedPhoto = true;
        f.MatchConfidence = "likely";
        f.CheckedOn = DateTime.Today.AddDays(5);
        Assert.IsFalse(f.IsValid, "The check can't be in the future.");

        // The data layer makes the same checks whatever the business object says.
        var dal = new Mcm.CaseManager.Dal.Postgres.FindingDal(TestDatabase.SessionsFor(editor));
        var today = McmTime.LocalDate(DateTimeOffset.UtcNow);
        var good = new FindingUpdate(Guid.Empty, caseId, participantId, "Synthetic registry", "registry_entry", null, null, null,
            null, null, ["photo"], "likely", null, today, null, 0);
        foreach (var bad in new[]
        {
            good with { CheckedOn = today.AddDays(5) },
            good with { RecordDate = today.AddDays(1) },
            good with { MatchedOn = [] },
            good with { MatchedOn = ["shoe size"] },
            good with { RecordType = "rumor" },
            good with { MatchConfidence = "certain" },
            good with { Source = " " },
            good with { Source = new string('s', 201) },
        })
            await Assert.ThrowsExactlyAsync<ChangeRefusedException>(async () => await dal.AddAsync(bad));

        var disabled = await TestData.CreateUserAsync("case_worker");
        await TestData.DisableAsync(disabled);
        await Assert.ThrowsExactlyAsync<ChangeRefusedException>(async () => await dal.AddAsync(good with { CheckedById = disabled }));
        var admin = await TestData.CreateUserAsync("administrator");
        await Assert.ThrowsExactlyAsync<ChangeRefusedException>(async () => await dal.AddAsync(good with { CheckedById = admin }));

        var (id, version) = await dal.AddAsync(good);
        await Assert.ThrowsExactlyAsync<ChangeRefusedException>(async () =>
            await dal.UpdateAsync(good with { Id = id, Version = version, CheckedById = null }));
        var newer = await dal.UpdateAsync(good with { Id = id, Version = version, CheckedById = editor, Notes = "Synthetic note" });
        await Assert.ThrowsExactlyAsync<ConcurrencyException>(async () =>
            await dal.UpdateAsync(good with { Id = id, Version = version, CheckedById = editor, Notes = "Stale" }));
        await Assert.ThrowsExactlyAsync<RecordNotFoundException>(async () =>
            await dal.UpdateAsync(good with { Id = Guid.NewGuid(), Version = newer, CheckedById = editor }));

        // Someone who can't change the case can't add one.
        var stranger = await TestData.CreateUserAsync("case_worker");
        await Assert.ThrowsExactlyAsync<RecordNotFoundException>(async () =>
            await new Mcm.CaseManager.Dal.Postgres.FindingDal(TestDatabase.SessionsFor(stranger)).AddAsync(good));
    }
}

using Csla;
using Csla.Testing;
using Dapper;
using Mcm.CaseManager.Business.Cases;
using Mcm.CaseManager.Business.Tasks;
using Mcm.CaseManager.Dal;
using static Mcm.CaseManager.Tests.PeopleTests;

namespace Mcm.CaseManager.Tests;

/// <summary>
/// Publicity (CASE-19), the consent it needs (CASE-28), shared public information (CASE-29) and
/// take-down tasks on withdrawal and closure (CASE-30).
/// </summary>
[TestClass]
public sealed class PublicityTests
{
    private static string Unique(string stem) => stem + Guid.NewGuid().ToString("N")[..8];

    private static async Task<Dictionary<string, Guid>> IdsAsync(string table)
    {
        await using var s = await TestDatabase.SessionsFor(null).BeginAsync();
        var rows = await s.Connection.QueryAsync<(Guid Id, string Name)>(s.Command($"SELECT id, name FROM mcm.{table}", null));
        await s.CommitAsync();
        return rows.ToDictionary(r => r.Name, r => r.Id);
    }

    private static async Task<List<(Guid Id, string Title, Guid Owner, Guid? PublicityId)>> TakeDownTasksAsync(Guid caseId)
    {
        await using var s = await TestDatabase.SessionsFor(null).BeginAsync();
        var rows = await s.Connection.QueryAsync<(Guid, string, Guid, Guid?)>(s.Command(
            "SELECT id, title, owner_user_id, publicity_id FROM mcm.task WHERE case_id = @caseId AND status = 'open' ORDER BY title", new { caseId }));
        await s.CommitAsync();
        return [.. rows];
    }

    private static async Task<PublicityEdit> RecordAsync(CslaTestHost host, Guid caseId, Guid typeId, string? source = null)
    {
        var p = await host.GetDataPortal<PublicityEdit>().PortalCreateAsync(caseId);
        p.TypeId = typeId.ToString();
        p.WhereRan = "Synthetic town square";
        p.StartedOn = new DateTime(2026, 3, 5);
        p.Source = source;
        return await p.SaveAsync();
    }

    /// <summary>A minor's case with a parent's form covering <paramref name="services"/>, the editor the lead.</summary>
    private static async Task<(Guid CaseId, Guid FormId)> CaseWithConsentAsync(Guid editor, params string[] services)
    {
        var caseId = await TestData.CreateCaseAsync();
        await TestData.AssignAsync(caseId, editor, "edit", lead: true);
        var subject = await TestData.CreatePersonAsync("Sample", Unique("Subject"), birthDate: new DateTime(2014, 5, 1));
        var parent = await TestData.CreatePersonAsync("Sample", Unique("Signer"));
        var ids = await IdsAsync("consent_service");
        await using var host = HostFor(await SignInAsync(editor));
        foreach (var (person, role) in new[] { (subject, ParticipantRoles.Subject), (parent, ParticipantRoles.ParentGuardian) })
        {
            var p = await host.GetDataPortal<CaseParticipantEdit>().PortalCreateAsync(caseId);
            p.PersonId = person;
            p.Role = role;
            p = await p.SaveAsync();
        }
        var form = await host.GetDataPortal<ConsentEdit>().PortalCreateAsync(caseId);
        form.SignedByPersonId = parent.ToString();
        form.Authority = ConsentAuthorities.Parent;
        form.SignedOn = new DateTime(2026, 3, 2);
        foreach (var name in services)
            form.SetCovers(ids[name], true);
        form.ValidationMethod = ConsentValidations.SelfieWithId;
        form = await form.SaveAsync();
        await host.GetDataPortal<VerifyConsentCommand>().PortalExecuteAsync(caseId, form.Id);
        return (caseId, form.Id);
    }

    [TestMethod]
    public async Task PublicityNeedsConsentUnlessItIsSharedPublicInformation()
    {
        var editor = await TestData.CreateUserAsync("case_worker");
        var caseId = await TestData.CreateCaseAsync();
        await TestData.AssignAsync(caseId, editor, "edit", lead: true);
        var types = await IdsAsync("publicity_type");

        await using var host = HostFor(await SignInAsync(editor));
        await Assert.ThrowsExactlyAsync<DataPortalException>(async () => await RecordAsync(host, caseId, types["Poster or flyer"]));

        var p = await host.GetDataPortal<PublicityEdit>().PortalCreateAsync(caseId);
        p.TypeId = types["Shared public information"].ToString();
        p.StartedOn = new DateTime(2026, 3, 5);
        Assert.IsFalse(p.IsValid, "Shared public information gives its source (CASE-29).");
        p.Source = "https://news.example.org/synthetic-story";
        p = await p.SaveAsync();

        var c = await host.GetDataPortal<CaseEdit>().PortalFetchAsync(caseId);
        Assert.HasCount(1, c.Publicity);
        Assert.IsTrue(c.Publicity.Single().IsRunning);
        Assert.IsNull(c.Publicity.Single().Service, "It needs no consent.");
    }

    [TestMethod]
    public async Task ADirectorApprovesAndWithdrawalOrClosingMakesTakeDownTasks()
    {
        var editor = await TestData.CreateUserAsync("case_worker");
        var director = await TestData.CreateUserAsync("director");
        var (caseId, formId) = await CaseWithConsentAsync(editor, "Flyers and posters", "Alerts", "Search assistance");
        var types = await IdsAsync("publicity_type");

        Guid flyer, alert;
        await using (var host = HostFor(await SignInAsync(editor)))
        {
            flyer = (await RecordAsync(host, caseId, types["Poster or flyer"])).Id;
            alert = (await RecordAsync(host, caseId, types["Alert"])).Id;
            var p = await host.GetDataPortal<PublicityEdit>().PortalFetchAsync(flyer);
            Assert.IsFalse(p.CanApprove);
            await Assert.ThrowsExactlyAsync<Csla.Security.SecurityException>(async () =>
                await host.GetDataPortal<ApprovePublicityCommand>().PortalExecuteAsync(caseId, flyer));
        }
        await using (var host = HostFor(await SignInAsync(director)))
        {
            var p = await host.GetDataPortal<PublicityEdit>().PortalFetchAsync(flyer);
            Assert.IsTrue(p.CanApprove);
            await host.GetDataPortal<ApprovePublicityCommand>().PortalExecuteAsync(caseId, flyer);
            p = await host.GetDataPortal<PublicityEdit>().PortalFetchAsync(flyer);
            Assert.IsNotNull(p.ApprovedAt);
        }

        await using (var host = HostFor(await SignInAsync(editor)))
        {
            // Withdrawn: each running flyer and alert gets a take-down task for the lead, and
            // search assistance a task to stop it (CASE-30).
            await host.GetDataPortal<WithdrawConsentCommand>().PortalExecuteAsync(caseId, formId, "Father called to withdraw it (synthetic).");
            var tasks = await TakeDownTasksAsync(caseId);
            Assert.HasCount(3, tasks);
            Assert.IsTrue(tasks.All(t => t.Owner == editor));
            Assert.AreEqual(2, tasks.Count(t => t.PublicityId is not null));
            Assert.IsTrue(tasks.Any(t => t.Title == "Stop search assistance"));
            // Approving, or recording more, now needs a new form.
            await Assert.ThrowsExactlyAsync<DataPortalException>(async () => await RecordAsync(host, caseId, types["Alert"]));

            // Done: the publicity's end date is recorded.
            var flyerTask = tasks.Single(t => t.PublicityId == flyer).Id;
            var task = await host.GetDataPortal<TaskEdit>().PortalFetchAsync(flyerTask);
            Assert.AreEqual(flyer, task.PublicityId);
            task.Complete("Taken down (synthetic).");
            task = await task.SaveAsync();
            var p = await host.GetDataPortal<PublicityEdit>().PortalFetchAsync(flyer);
            Assert.IsNotNull(p.EndedOn);

            // Ended by hand: its open take-down task is done with.
            p = await host.GetDataPortal<PublicityEdit>().PortalFetchAsync(alert);
            p.EndedOn = new DateTime(2026, 3, 20);
            p = await p.SaveAsync();
            Assert.HasCount(1, await TakeDownTasksAsync(caseId), "Only the stop-search task is left.");
        }
    }

    [TestMethod]
    public async Task UntickingAServiceTakesItDownAndItDoesNotRestartWithoutConsent()
    {
        var editor = await TestData.CreateUserAsync("case_worker");
        var (caseId, formId) = await CaseWithConsentAsync(editor, "Flyers and posters", "Social media");
        var types = await IdsAsync("publicity_type");
        var services = await IdsAsync("consent_service");
        await using var host = HostFor(await SignInAsync(editor));
        var flyer = await RecordAsync(host, caseId, types["Poster or flyer"]);

        // The form no longer covers flyers: the running flyer gets a take-down task (CASE-30).
        var form = await host.GetDataPortal<ConsentEdit>().PortalFetchAsync(formId);
        form.SetCovers(services["Flyers and posters"], false);
        form = await form.SaveAsync();
        var tasks = await TakeDownTasksAsync(caseId);
        Assert.AreEqual(flyer.Id, tasks.Single().PublicityId);

        // Ended, it isn't started again without consent (CASE-28); a future end date is refused.
        var p = await host.GetDataPortal<PublicityEdit>().PortalFetchAsync(flyer.Id);
        p.EndedOn = DateTime.Today.AddDays(30);
        await Assert.ThrowsExactlyAsync<DataPortalException>(async () => await p.SaveAsync());
        p = await host.GetDataPortal<PublicityEdit>().PortalFetchAsync(flyer.Id);
        p.EndedOn = new DateTime(2026, 3, 20);
        p = await p.SaveAsync();
        Assert.IsEmpty(await TakeDownTasksAsync(caseId), "Ending it by hand completes its take-down task.");
        p.EndedOn = null;
        await Assert.ThrowsExactlyAsync<DataPortalException>(async () => await p.SaveAsync());
    }

    [TestMethod]
    public async Task ACorrectedFormCheckedAgainCancelsItsTakeDownTasks()
    {
        var editor = await TestData.CreateUserAsync("case_worker");
        var (caseId, formId) = await CaseWithConsentAsync(editor, "Flyers and posters");
        var types = await IdsAsync("publicity_type");
        await using var host = HostFor(await SignInAsync(editor));
        await RecordAsync(host, caseId, types["Poster or flyer"]);

        var form = await host.GetDataPortal<ConsentEdit>().PortalFetchAsync(formId);
        form.SignedOn = new DateTime(2026, 3, 3);
        form = await form.SaveAsync();
        Assert.HasCount(1, await TakeDownTasksAsync(caseId), "It doesn't count until it is checked again.");
        await host.GetDataPortal<VerifyConsentCommand>().PortalExecuteAsync(caseId, formId);
        Assert.IsEmpty(await TakeDownTasksAsync(caseId));
        var c = await host.GetDataPortal<CaseEdit>().PortalFetchAsync(caseId);
        Assert.IsTrue(c.Publicity.Single().IsRunning, "The flyer stays up.");
    }

    [TestMethod]
    public async Task WithdrawingAFormThatStoppedCountingStillTakesDownWhatRuns()
    {
        var editor = await TestData.CreateUserAsync("case_worker");
        var (caseId, formId) = await CaseWithConsentAsync(editor, "Flyers and posters");
        var types = await IdsAsync("publicity_type");
        await using var host = HostFor(await SignInAsync(editor));
        var flyer = await RecordAsync(host, caseId, types["Poster or flyer"]);

        // As a form recorded before signatures had to be validated (CASE-32).
        await using (var s = await TestDatabase.SessionsFor(null).BeginAsync())
        {
            await s.Connection.ExecuteAsync(s.Command("UPDATE mcm.consent SET validation_method = NULL WHERE id = @formId", new { formId }));
            await s.CommitAsync();
        }
        Assert.IsEmpty(await TakeDownTasksAsync(caseId));
        await host.GetDataPortal<WithdrawConsentCommand>().PortalExecuteAsync(caseId, formId, "Synthetic letter of 3/9.");
        Assert.AreEqual(flyer.Id, (await TakeDownTasksAsync(caseId)).Single().PublicityId);
    }

    [TestMethod]
    public async Task ClosingTheCaseTakesDownWhatIsStillRunning()
    {
        var editor = await TestData.CreateUserAsync("case_worker");
        var director = await TestData.CreateUserAsync("director");
        var (caseId, _) = await CaseWithConsentAsync(editor, "Social media");
        var types = await IdsAsync("publicity_type");
        await using (var host = HostFor(await SignInAsync(editor)))
        {
            await RecordAsync(host, caseId, types["Social media post"]);
            await RecordAsync(host, caseId, types["Shared public information"], "Synthetic sheriff's press release");
        }
        await using (var host = HostFor(await SignInAsync(director)))
        {
            var close = await host.GetDataPortal<CaseClosureEdit>().PortalCreateAsync(caseId);
            close.Reason = "Located safe (synthetic).";
            close = await close.SaveAsync();
            Assert.IsTrue(close.Closed);
        }
        var tasks = await TakeDownTasksAsync(caseId);
        Assert.HasCount(2, tasks, "Closing takes down everything still running, shared public information too.");
        Assert.IsTrue(tasks.All(t => t.Owner == editor && t.PublicityId is not null), "The lead contact gets them (CASE-26).");
    }
}

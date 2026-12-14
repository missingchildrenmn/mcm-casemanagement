using Csla;
using Csla.Rules;
using Csla.Rules.CommonRules;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.Cases;

// The Directors' possible-connections review (LINK-3, LINK-6) of the pairs the cross-case match
// check finds (LINK-2). Directors only, checked again in SQL.

/// <summary>A case one of the two people is on.</summary>
[CslaImplementProperties]
public partial class MatchCaseInfo : ReadOnlyBase<MatchCaseInfo>
{
    public partial Guid CaseId { get; private set; }
    public partial string Number { get; private set; }
    public partial bool IsOpen { get; private set; }
    public partial string? Category { get; private set; }
    public partial string? Lead { get; private set; }
    public partial string Role { get; private set; }
    public partial bool CanSee { get; private set; }

    [FetchChild]
    private void FetchChild(MatchCaseData data)
    {
        LoadProperty(CaseIdProperty, data.CaseId);
        LoadProperty(NumberProperty, data.Number);
        LoadProperty(IsOpenProperty, data.IsOpen);
        LoadProperty(CategoryProperty, data.Category);
        LoadProperty(LeadProperty, data.Lead);
        LoadProperty(RoleProperty, data.Role);
        LoadProperty(CanSeeProperty, data.CanSee);
    }
}

public partial class MatchCaseList : ReadOnlyListBase<MatchCaseList, MatchCaseInfo>
{
    [FetchChild]
    private async Task FetchChild(IReadOnlyList<MatchCaseData> rows, [Inject] IChildDataPortal<MatchCaseInfo> childPortal)
    {
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
    }
}

/// <summary>One of the two people in a pair.</summary>
[CslaImplementProperties]
public partial class MatchPersonInfo : ReadOnlyBase<MatchPersonInfo>
{
    public partial Guid Id { get; private set; }
    public partial string Name { get; private set; }
    public partial DateTime? BirthDate { get; private set; }
    public partial int? BirthYear { get; private set; }
    public partial bool Merged { get; private set; }
    public partial bool CanSee { get; private set; }

    /// <summary>On the MCM team (LINK-6, TEAM-8): only Directors see this pair.</summary>
    public partial bool IsTeamPerson { get; private set; }

    /// <summary>PER-8: the person's whereabouts and contact details aren't shared.</summary>
    public partial bool DoNotDisclose { get; private set; }

    /// <summary>The Director may merge this record (PER-6).</summary>
    public partial bool CanMerge { get; private set; }

    public partial MatchCaseList Cases { get; private set; }

    [FetchChild]
    private async Task FetchChild(MatchPersonData data, [Inject] IChildDataPortal<MatchCaseList> casesPortal)
    {
        LoadProperty(IdProperty, data.Id);
        LoadProperty(NameProperty, data.Name);
        LoadProperty(BirthDateProperty, data.BirthDate);
        LoadProperty(BirthYearProperty, data.BirthYear);
        LoadProperty(MergedProperty, data.Merged);
        LoadProperty(CanSeeProperty, data.CanSee);
        LoadProperty(IsTeamPersonProperty, data.IsTeamPerson);
        LoadProperty(DoNotDiscloseProperty, data.DoNotDisclose);
        LoadProperty(CanMergeProperty, data.CanMerge);
        LoadProperty(CasesProperty, await casesPortal.FetchChildAsync(data.Cases));
    }
}

/// <summary>A pair of person records that may be the same person.</summary>
[CslaImplementProperties]
public partial class MatchCandidateInfo : ReadOnlyBase<MatchCandidateInfo>
{
    public partial Guid Id { get; private set; }
    public partial MatchPersonInfo PersonA { get; private set; }
    public partial MatchPersonInfo PersonB { get; private set; }

    /// <summary>What matched, in words ("same phone; name similar").</summary>
    public partial string MatchedText { get; private set; }

    public partial DateTime FirstFoundAt { get; private set; }
    public partial DateTime LastFoundAt { get; private set; }
    public partial string Status { get; private set; }
    public partial string? DecidedByName { get; private set; }
    public partial DateTime? DecidedAt { get; private set; }
    public partial string? Note { get; private set; }

    [FetchChild]
    private async Task FetchChild(MatchCandidateData data, [Inject] IChildDataPortal<MatchPersonInfo> personPortal)
    {
        LoadProperty(IdProperty, data.Id);
        LoadProperty(PersonAProperty, await personPortal.FetchChildAsync(data.PersonA));
        LoadProperty(PersonBProperty, await personPortal.FetchChildAsync(data.PersonB));
        LoadProperty(MatchedTextProperty, MatchText.Describe(data.MatchedOn, data.NameSimilarity));
        LoadProperty(FirstFoundAtProperty, data.FirstFoundAt.UtcDateTime);
        LoadProperty(LastFoundAtProperty, data.LastFoundAt.UtcDateTime);
        LoadProperty(StatusProperty, data.Status);
        LoadProperty(DecidedByNameProperty, data.DecidedByName);
        LoadProperty(DecidedAtProperty, data.DecidedAt?.UtcDateTime);
        LoadProperty(NoteProperty, data.Note);
    }
}

/// <summary>How the review describes a match.</summary>
public static class MatchText
{
    public static string Describe(IEnumerable<string> matchedOn, double nameSimilarity)
    {
        var parts = matchedOn.Select(m => m switch
        {
            "phone" => "same phone",
            "email" => "same email",
            "address" => "same address",
            "social" => "same social media account",
            "plate" => "same plate",
            "date_of_birth" => "same date of birth",
            "age" => "about the same age",
            _ => m,
        }).ToList();
        // Stored as a real: compare at that precision, so 0.9 counts as 0.9.
        var similarity = (float)nameSimilarity;
        parts.Add(similarity >= 0.9f ? "same name" : similarity >= 0.6f ? "name similar" : "name somewhat similar");
        return string.Join("; ", parts);
    }

    public static string Decision(string status) => status switch
    {
        MatchDecisions.SamePerson => "Same person",
        MatchDecisions.RelatedCases => "Related cases",
        MatchDecisions.NotSame => "Not the same person",
        _ => "Open",
    };
}

/// <summary>The possible connections waiting for a Director, or those already decided (LINK-3).</summary>
[DataPortalExtensions(Prefix = "Portal")]
public partial class PossibleConnections : ReadOnlyListBase<PossibleConnections, MatchCandidateInfo>
{
    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(PossibleConnections), new IsInRole(AuthorizationActions.GetObject, McmRoles.Director));

    [Fetch]
    private async Task Fetch(bool decided, [Inject] IMatchDal dal, [Inject] IAuditDal audit, [Inject] IDalSessionFactory sessions,
        [Inject] IChildDataPortal<MatchCandidateInfo> childPortal)
    {
        await using var session = await sessions.BeginAsync();
        var rows = await dal.ListAsync(decided);
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
        // The people shown, and the case numbers shown with them (as a case lookup shows them).
        Guid[] people = [.. rows.SelectMany(r => new[] { r.PersonA.Id, r.PersonB.Id }).Distinct()];
        Guid[] cases = [.. rows.SelectMany(r => r.PersonA.Cases.Concat(r.PersonB.Cases)).Select(c => c.CaseId).Distinct()];
        if (people.Length > 0)
            await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.View, RecordType: "person", RecordIds: people, Detail: "possible connections"));
        if (cases.Length > 0)
            await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.CaseLookup, RecordType: "case", RecordIds: cases, Detail: "possible connections"));
        await session.CommitAsync();
    }
}

/// <summary>A Director's decision on a possible connection (LINK-3).</summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class MatchDecisionCommand : CommandBase<MatchDecisionCommand>
{
    public partial bool Done { get; private set; }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(MatchDecisionCommand), new IsInRole(AuthorizationActions.EditObject, McmRoles.Director));

    /// <summary>Same person, or not the same person.</summary>
    [Execute]
    private async Task Execute(Guid candidateId, string decision, string? note, [Inject] IMatchDal dal)
    {
        await dal.DecideAsync(candidateId, decision, note);
        LoadProperty(DoneProperty, true);
    }

    /// <summary>Related cases: links <paramref name="caseId"/> (one person's) to <paramref name="otherCaseId"/> (the other's).</summary>
    [Execute]
    private async Task Execute(Guid candidateId, Guid caseId, Guid otherCaseId, string reason, [Inject] IMatchDal dal)
    {
        await dal.DecideRelatedAsync(candidateId, caseId, otherCaseId, reason);
        LoadProperty(DoneProperty, true);
    }
}

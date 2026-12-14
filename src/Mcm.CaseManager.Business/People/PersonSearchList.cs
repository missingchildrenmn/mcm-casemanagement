using Csla;
using Csla.Rules;
using Csla.Rules.CommonRules;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.People;

/// <summary>One person found by a search, with what matched.</summary>
[CslaImplementProperties]
public partial class PersonSearchInfo : ReadOnlyBase<PersonSearchInfo>
{
    public partial Guid Id { get; private set; }
    public partial string GivenName { get; private set; }
    public partial string FamilyName { get; private set; }
    public partial DateTime? BirthDate { get; private set; }
    public partial int? BirthYear { get; private set; }
    public partial string? PrimaryLanguage { get; private set; }
    public partial bool InterpreterNeeded { get; private set; }

    /// <summary>name, other name, phone or email.</summary>
    public partial string MatchedOn { get; private set; }

    /// <summary>The other name, phone or email that matched; null for the person's own name.</summary>
    public partial string? MatchedText { get; private set; }

    public partial double Score { get; private set; }

    /// <summary>A previously encountered person, as far as the user may be told (PEP-6, PEP-7).</summary>
    public partial bool IsPep { get; private set; }

    /// <summary>PER-8: the person's whereabouts and contact details aren't shared.</summary>
    public partial bool DoNotDisclose { get; private set; }

    public string FullName => PersonValues.FullName(GivenName, FamilyName);

    [FetchChild]
    private void FetchChild(PersonSearchData data)
    {
        LoadProperty(IdProperty, data.Id);
        LoadProperty(GivenNameProperty, data.GivenName);
        LoadProperty(FamilyNameProperty, data.FamilyName);
        LoadProperty(BirthDateProperty, data.BirthDate);
        LoadProperty(BirthYearProperty, data.BirthYear);
        LoadProperty(PrimaryLanguageProperty, data.PrimaryLanguage);
        LoadProperty(InterpreterNeededProperty, data.InterpreterNeeded);
        LoadProperty(MatchedOnProperty, data.MatchedOn);
        LoadProperty(MatchedTextProperty, data.MatchedText);
        LoadProperty(ScoreProperty, data.Score);
        LoadProperty(IsPepProperty, data.IsPep);
        LoadProperty(DoNotDiscloseProperty, data.DoNotDisclose);
    }
}

/// <summary>
/// People search (PER-4): by any name or other name, phone or email, tolerant of misspellings,
/// accents, word order and partial input. Only people the user may see are returned (filtered
/// in SQL), and every search is written to the access log with what was searched for (AUD-2).
/// </summary>
[DataPortalExtensions(Prefix = "Portal")]
public partial class PersonSearchList : ReadOnlyListBase<PersonSearchList, PersonSearchInfo>
{
    /// <summary>Most results one search returns.</summary>
    public const int MaxResults = 50;

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
    {
        BusinessRules.AddRule(typeof(PersonSearchList),
            new IsInRole(AuthorizationActions.GetObject, McmRoles.RecordRoles));
    }

    [Fetch]
    private async Task Fetch(
        string query,
        [Inject] IPersonDal dal,
        [Inject] IAuditDal audit,
        [Inject] IDalSessionFactory sessions,
        [Inject] IChildDataPortal<PersonSearchInfo> childPortal)
    {
        query = (query ?? string.Empty).Trim();
        if (query.Length > 200)
            query = query[..200];

        await using var session = await sessions.BeginAsync();
        var rows = query.Length == 0 ? [] : await dal.SearchAsync(query, MaxResults);
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;

        // The search text goes only to the protected access log, never to server logs (SEC-8).
        await audit.WriteAccessAsync(new AccessLogEntry(
            AccessAction.Search, RecordType: "person", RecordIds: [.. rows.Select(r => r.Id)],
            Detail: "people search: " + query));
        await session.CommitAsync();
    }
}

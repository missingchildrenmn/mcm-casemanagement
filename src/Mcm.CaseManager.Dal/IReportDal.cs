namespace Mcm.CaseManager.Dal;

/// <summary>
/// Aggregate, de-identified reports (RPT-1 to RPT-6): counts only, never a name, a number or
/// free text. Directors and Reporters (RPT-3); checked again in SQL. Small counts are hidden by
/// the business layer (RPT-5) before anything is shown or exported.
/// </summary>
public interface IReportDal
{
    /// <summary>The counts for a period (MCM's dates, both included); null when the user may not run reports.</summary>
    Task<StatisticsData?> GetStatisticsAsync(DateOnly from, DateOnly to, bool includeBackEntered = true, CancellationToken ct = default);

    /// <summary>Cases counted by tag (RPT-6); null when the user may not run reports.</summary>
    Task<TagCountsData?> GetTagCountsAsync(DateOnly from, DateOnly to, string mode, bool includeBackEntered = true, CancellationToken ct = default);
}

public static class ReportTables
{
    public const string InquiriesByType = "inquiries_type";
    public const string InquiriesByChannel = "inquiries_channel";
    public const string IntakeDecisions = "intake_decisions";
    public const string CasesOpenedByCategory = "cases_opened_category";
    public const string CasesOpenedByAge = "cases_opened_age";
    public const string CasesClosedByCategory = "cases_closed_category";
    public const string CasesClosedByAge = "cases_closed_age";
    public const string OpeningVsClosing = "opening_vs_closing";
    public const string ActivitiesByType = "activities_type";
    public const string ReferralsByAgency = "referrals_agency";
    public const string ReferralsByStatus = "referrals_status";
    public const string InterpretersByLanguage = "interpreters_language";
    public const string TaskTimeliness = "task_timeliness";
}

public static class TagReportModes
{
    /// <summary>Cases closed in the period, counted by the tags they had when they closed.</summary>
    public const string AtClosure = "closure";

    /// <summary>Cases open at any time in the period, counted by every tag applied during the case.</summary>
    public const string AnyTime = "any";
}

/// <summary>One count. <paramref name="Column"/> is set for a two-way table (opening vs closing category).</summary>
public sealed record StatCount(string Table, string Row, string? Column, int Sort, int Count);

public sealed record StatisticsData(int MinCount, IReadOnlyList<StatCount> Counts);

/// <param name="Count">Cases with the tag or any tag below it, each counted once.</param>
public sealed record TagCountData(Guid TagId, Guid? ParentId, string Path, int Depth, int Count);

public sealed record TagCountsData(int MinCount, IReadOnlyList<TagCountData> Tags);

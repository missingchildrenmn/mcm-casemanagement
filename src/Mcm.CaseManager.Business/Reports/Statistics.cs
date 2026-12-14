using System.Globalization;
using System.Text;
using Csla;
using Csla.Rules;
using Csla.Rules.CommonRules;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.Reports;

// Aggregate, de-identified reports (RPT-1 to RPT-6) for Directors and Reporters (RPT-3). Small
// counts are hidden here, on the server (RPT-5): the hidden numbers never reach the page or an
// export. Every run and export is in the access log.

/// <summary>One line of a report table: a label (and, in a two-way table, a column) and its count as shown.</summary>
[CslaImplementProperties]
public partial class StatRowInfo : ReadOnlyBase<StatRowInfo>
{
    public partial string Label { get; private set; }
    public partial string? Column { get; private set; }

    /// <summary>The count, or "&lt;N" when hidden (RPT-5).</summary>
    public partial string Value { get; private set; }

    [FetchChild]
    private void FetchChild(string label, string column, string value)
    {
        LoadProperty(LabelProperty, label);
        LoadProperty(ColumnProperty, column.Length == 0 ? null : column);
        LoadProperty(ValueProperty, value);
    }
}

public partial class StatRowList : ReadOnlyListBase<StatRowList, StatRowInfo>
{
    [FetchChild]
    private async Task FetchChild(IReadOnlyList<(string Label, string? Column, string Value)> rows, [Inject] IChildDataPortal<StatRowInfo> childPortal)
    {
        using (LoadListMode)
        {
            foreach (var (label, column, value) in rows)
                Add(await childPortal.FetchChildAsync(label, column ?? string.Empty, value));
        }
        IsReadOnly = true;
    }
}

/// <summary>A report table.</summary>
[CslaImplementProperties]
public partial class StatTableInfo : ReadOnlyBase<StatTableInfo>
{
    public partial string Key { get; private set; }
    public partial string Title { get; private set; }

    /// <summary>Rows are pairs (opening and closing category): no total.</summary>
    public partial bool IsTwoWay { get; private set; }

    public partial StatRowList Rows { get; private set; }

    /// <summary>The total as shown, or null for a two-way table.</summary>
    public partial string? Total { get; private set; }

    [FetchChild]
    private async Task FetchChild(string key, IReadOnlyList<StatCount> counts, int min, [Inject] IChildDataPortal<StatRowList> rowsPortal)
    {
        var twoWay = counts.Any(c => c.Column is not null);
        var ordered = counts.OrderBy(c => c.Sort).ThenBy(c => StatisticsText.Row(key, c.Row), StringComparer.CurrentCulture).ToList();
        var hidden = SmallCounts.Suppress([.. ordered.Select(c => (c.Row, c.Column ?? string.Empty, c.Count))], min);
        LoadProperty(KeyProperty, key);
        LoadProperty(TitleProperty, StatisticsText.Title(key));
        LoadProperty(IsTwoWayProperty, twoWay);
        // A two-way table lists only the pairs that happened.
        LoadProperty(RowsProperty, await rowsPortal.FetchChildAsync((IReadOnlyList<(string, string?, string)>)
            [.. ordered.Select((c, i) => (c, i)).Where(x => !twoWay || x.c.Count > 0)
                .Select(x => (StatisticsText.Row(key, x.c.Row), x.c.Column, SmallCounts.Show(x.c.Count, min, hidden[x.i])))]));
        LoadProperty(TotalProperty, twoWay || key == ReportTables.TaskTimeliness ? null : SmallCounts.Show(counts.Sum(c => c.Count), min));
    }
}

public partial class StatTableList : ReadOnlyListBase<StatTableList, StatTableInfo>
{
    [FetchChild]
    private async Task FetchChild(IReadOnlyList<StatCount> counts, int min, [Inject] IChildDataPortal<StatTableInfo> childPortal)
    {
        using (LoadListMode)
        {
            foreach (var key in StatisticsText.Order)
                Add(await childPortal.FetchChildAsync(key, (IReadOnlyList<StatCount>)[.. counts.Where(c => c.Table == key)], min));
        }
        IsReadOnly = true;
    }
}

/// <summary>
/// RPT-1, RPT-2: counts for a period, de-identified, with small counts hidden (RPT-5). Directors
/// and Reporters (RPT-3). Logged as a report, or as an export when exported (RPT-4).
/// </summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class StatisticsReport : ReadOnlyBase<StatisticsReport>
{
    public partial DateTime From { get; private set; }
    public partial DateTime To { get; private set; }
    public partial int MinCount { get; private set; }
    public partial StatTableList Tables { get; private set; }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(StatisticsReport), new IsInRole(AuthorizationActions.GetObject, McmRoles.Director, McmRoles.Reporter));

    [Fetch]
    private async Task Fetch(DateTime from, DateTime to, bool forExport, [Inject] IReportDal dal, [Inject] IAuditDal audit,
        [Inject] IDalSessionFactory sessions, [Inject] IChildDataPortal<StatTableList> tablesPortal)
    {
        var (start, end) = ReportPeriod.Check(from, to);
        await using var session = await sessions.BeginAsync();
        var data = await dal.GetStatisticsAsync(start, end)
            ?? throw new Csla.Security.SecurityException("Reports are for Directors and Reporters.");
        LoadProperty(FromProperty, from.Date);
        LoadProperty(ToProperty, to.Date);
        LoadProperty(MinCountProperty, data.MinCount);
        LoadProperty(TablesProperty, await tablesPortal.FetchChildAsync(data.Counts, data.MinCount));
        await audit.WriteAccessAsync(new AccessLogEntry(forExport ? AccessAction.Export : AccessAction.Report, RecordType: "statistics",
            Detail: $"statistics report {start:yyyy-MM-dd} to {end:yyyy-MM-dd}"));
        await session.CommitAsync();
    }

    /// <summary>The report as CSV (RFC 4180): one line per count, hidden counts as shown.</summary>
    public string ToCsv()
    {
        var csv = new StringBuilder("Table,Row,Column,Count\r\n");
        foreach (var t in Tables)
        {
            foreach (var r in t.Rows)
                csv.Append(Csv.Field(t.Title)).Append(',').Append(Csv.Field(r.Label)).Append(',')
                   .Append(Csv.Field(r.Column ?? string.Empty)).Append(',').Append(Csv.Field(r.Value)).Append("\r\n");
            if (t.Total is not null)
                csv.Append(Csv.Field(t.Title)).Append(",\"Total\",,").Append(Csv.Field(t.Total)).Append("\r\n");
        }
        return csv.ToString();
    }
}

/// <summary>One tag's count (RPT-6).</summary>
[CslaImplementProperties]
public partial class TagCountInfo : ReadOnlyBase<TagCountInfo>
{
    public partial string Path { get; private set; }
    public partial int Depth { get; private set; }
    public partial string Value { get; private set; }

    [FetchChild]
    private void FetchChild(TagCountData data, int min)
    {
        LoadProperty(PathProperty, data.Path);
        LoadProperty(DepthProperty, data.Depth);
        LoadProperty(ValueProperty, SmallCounts.Show(data.Count, min));
    }
}

/// <summary>
/// RPT-6: cases counted by tag, a tag's count including cases with any tag below it (each case
/// once per tag), by the tags at closure or any tag applied during the case. Small counts hidden
/// (RPT-5). Directors and Reporters.
/// </summary>
[DataPortalExtensions(Prefix = "Portal")]
public partial class TagReport : ReadOnlyListBase<TagReport, TagCountInfo>
{
    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(TagReport), new IsInRole(AuthorizationActions.GetObject, McmRoles.Director, McmRoles.Reporter));

    [Fetch]
    private async Task Fetch(DateTime from, DateTime to, string mode, bool forExport, [Inject] IReportDal dal, [Inject] IAuditDal audit,
        [Inject] IDalSessionFactory sessions, [Inject] IChildDataPortal<TagCountInfo> childPortal)
    {
        var (start, end) = ReportPeriod.Check(from, to);
        if (mode is not (TagReportModes.AtClosure or TagReportModes.AnyTime))
            throw new ArgumentException("Choose tags at closure or any time.", nameof(mode));
        await using var session = await sessions.BeginAsync();
        var data = await dal.GetTagCountsAsync(start, end, mode)
            ?? throw new Csla.Security.SecurityException("Reports are for Directors and Reporters.");
        using (LoadListMode)
        {
            foreach (var tag in data.Tags)
                Add(await childPortal.FetchChildAsync(tag, data.MinCount));
        }
        IsReadOnly = true;
        await audit.WriteAccessAsync(new AccessLogEntry(forExport ? AccessAction.Export : AccessAction.Report, RecordType: "statistics",
            Detail: $"tag report ({mode}) {start:yyyy-MM-dd} to {end:yyyy-MM-dd}"));
        await session.CommitAsync();
    }

    public string ToCsv()
    {
        var csv = new StringBuilder("Tag,Cases\r\n");
        foreach (var t in this)
            csv.Append(Csv.Field(t.Path)).Append(',').Append(Csv.Field(t.Value)).Append("\r\n");
        return csv.ToString();
    }
}

/// <summary>A report period: MCM's dates, both included, at most ten years.</summary>
public static class ReportPeriod
{
    public static (DateOnly From, DateOnly To) Check(DateTime from, DateTime to)
    {
        var start = DateOnly.FromDateTime(from);
        var end = DateOnly.FromDateTime(to);
        if (end < start)
            throw new ArgumentException("The period ends before it starts.");
        if (end.DayNumber - start.DayNumber > 3660)
            throw new ArgumentException("Choose a period of ten years or less.");
        return (start, end);
    }
}

/// <summary>RFC 4180 fields, safe to open in a spreadsheet.</summary>
public static class Csv
{
    /// <summary>Quotes a field, and stops a spreadsheet from reading it as a formula.</summary>
    public static string Field(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Length > 0 && value[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
            value = "'" + value;
        return "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }
}

/// <summary>Display text for the statistics report.</summary>
public static class StatisticsText
{
    public static readonly IReadOnlyList<string> Order =
    [
        ReportTables.InquiriesByType, ReportTables.InquiriesByChannel, ReportTables.IntakeDecisions,
        ReportTables.CasesOpenedByCategory, ReportTables.CasesOpenedByAge, ReportTables.CasesClosedByCategory, ReportTables.CasesClosedByAge,
        ReportTables.OpeningVsClosing, ReportTables.ActivitiesByType, ReportTables.ReferralsByAgency, ReportTables.ReferralsByStatus,
        ReportTables.Tips, ReportTables.InterpretersByLanguage, ReportTables.TaskTimeliness,
    ];

    public static string Title(string key) => key switch
    {
        ReportTables.InquiriesByType => "Inquiries by type",
        ReportTables.InquiriesByChannel => "Inquiries by channel",
        ReportTables.IntakeDecisions => "Intake decisions",
        ReportTables.CasesOpenedByCategory => "Cases opened, by opening category",
        ReportTables.CasesOpenedByAge => "Cases opened, adult or minor",
        ReportTables.CasesClosedByCategory => "Cases closed, by closing category",
        ReportTables.CasesClosedByAge => "Cases closed, adult or minor",
        ReportTables.OpeningVsClosing => "Cases closed: opening category and closing category",
        ReportTables.ActivitiesByType => "Activities by type",
        ReportTables.ReferralsByAgency => "Referrals by agency",
        ReportTables.ReferralsByStatus => "Referrals by status",
        ReportTables.Tips => "Tips",
        ReportTables.InterpretersByLanguage => "Interpreter use by language",
        ReportTables.TaskTimeliness => "Follow-up tasks with a due date",
        _ => key,
    };

    public static string Row(string table, string row) => (table, row) switch
    {
        (ReportTables.InquiriesByChannel, "phone") => "Phone",
        (ReportTables.InquiriesByChannel, "email") => "Email",
        (ReportTables.InquiriesByChannel, "web") => "Web",
        (ReportTables.InquiriesByChannel, "in_person") => "In person",
        (ReportTables.InquiriesByChannel, "other") => "Other",
        (ReportTables.InquiriesByChannel, "not_recorded") => "Not recorded",
        (ReportTables.IntakeDecisions, "accept") => "Accepted (case opened)",
        (ReportTables.IntakeDecisions, "decline") => "Declined",
        (ReportTables.IntakeDecisions, "refer") => "Referred elsewhere",
        (ReportTables.ReferralsByStatus, "sent") => "Sent",
        (ReportTables.ReferralsByStatus, "accepted") => "Accepted",
        (ReportTables.ReferralsByStatus, "declined") => "Declined",
        (ReportTables.ReferralsByStatus, "completed") => "Completed",
        (ReportTables.Tips, "received") => "Received",
        (ReportTables.Tips, "passed_to_agency") => "Passed to an agency (times)",
        (ReportTables.TaskTimeliness, "on_time") => "Done on time (in the period)",
        (ReportTables.TaskTimeliness, "late") => "Done late (in the period)",
        (ReportTables.TaskTimeliness, "overdue") => "Open and overdue (today)",
        _ => row,
    };
}

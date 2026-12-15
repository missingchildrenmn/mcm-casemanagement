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
    private async Task FetchChild(StatTableShown shown, [Inject] IChildDataPortal<StatRowList> rowsPortal)
    {
        LoadProperty(KeyProperty, shown.Key);
        LoadProperty(TitleProperty, StatisticsText.Title(shown.Key));
        LoadProperty(IsTwoWayProperty, shown.TwoWay);
        LoadProperty(RowsProperty, await rowsPortal.FetchChildAsync(shown.Rows));
        LoadProperty(TotalProperty, shown.Total);
    }
}

/// <summary>A table as it is shown: small counts hidden (RPT-5).</summary>
/// <param name="HiddenRows">The rows (as stored, not as shown) hidden or withheld.</param>
public sealed record StatTableShown(string Key, bool TwoWay, IReadOnlyList<(string Label, string? Column, string Value)> Rows, string? Total,
    IReadOnlySet<string> HiddenRows)
{
    /// <summary>
    /// Hides a table's small counts. A total is shown only where it means something; a one-way
    /// table's counts are checked against it only then. <paramref name="hiddenColumns"/> are columns
    /// whose total is hidden in another table: their counts are withheld here too, or they would add
    /// back up to it.
    /// </summary>
    public static StatTableShown Make(string key, IReadOnlyList<StatCount> counts, int min, IReadOnlySet<string>? hiddenColumns = null)
    {
        var twoWay = key == ReportTables.OpeningVsClosing;
        var hasTotal = !twoWay && key != ReportTables.TaskTimeliness;
        var ordered = counts.OrderBy(c => c.Sort).ThenBy(c => StatisticsText.Row(key, c.Row), StringComparer.CurrentCulture).ToList();
        var forced = ordered.Select((c, i) => (c, i))
            .Where(x => x.c.Count > 0 && x.c.Column is not null && hiddenColumns?.Contains(x.c.Column) == true)
            .Select(x => x.i).ToHashSet();
        var hidden = SmallCounts.Suppress([.. ordered.Select(c => (c.Row, c.Column ?? string.Empty, c.Count))], min,
            checkColumns: twoWay || hasTotal, forced: forced);
        // A two-way table lists only the pairs that happened.
        IReadOnlyList<(string, string?, string)> rows = [.. ordered.Select((c, i) => (c, i)).Where(x => !twoWay || x.c.Count > 0)
            .Select(x => (StatisticsText.Row(key, x.c.Row), x.c.Column, SmallCounts.Show(x.c.Count, min, hidden[x.i])))];
        return new StatTableShown(key, twoWay, rows, hasTotal ? SmallCounts.Show(counts.Sum(c => c.Count), min) : null,
            ordered.Where((c, i) => hidden[i]).Select(c => c.Row).ToHashSet(StringComparer.Ordinal));
    }
}

public partial class StatTableList : ReadOnlyListBase<StatTableList, StatTableInfo>
{
    [FetchChild]
    private async Task FetchChild(IReadOnlyList<StatCount> counts, int min, [Inject] IChildDataPortal<StatTableInfo> childPortal)
    {
        using (LoadListMode)
        {
            // A closing category hidden in its own table is withheld in the two-way table too, or
            // its counts there would add back up to it.
            var closed = StatTableShown.Make(ReportTables.CasesClosedByCategory, [.. counts.Where(c => c.Table == ReportTables.CasesClosedByCategory)], min);
            foreach (var key in StatisticsText.Order)
                Add(await childPortal.FetchChildAsync(key == ReportTables.CasesClosedByCategory ? closed
                    : StatTableShown.Make(key, [.. counts.Where(c => c.Table == key)], min,
                        key == ReportTables.OpeningVsClosing ? closed.HiddenRows : null)));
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

    /// <summary>HIST-3: whether records entered from the paper files are counted.</summary>
    public partial bool IncludesBackEntered { get; private set; }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(StatisticsReport), new IsInRole(AuthorizationActions.GetObject, McmRoles.Director, McmRoles.Reporter));

    [Fetch]
    private async Task Fetch(DateTime from, DateTime to, bool includeBackEntered, bool forExport, [Inject] IReportDal dal, [Inject] IAuditDal audit,
        [Inject] IDalSessionFactory sessions, [Inject] IChildDataPortal<StatTableList> tablesPortal)
    {
        var (start, end) = ReportPeriod.Check(from, to);
        await using var session = await sessions.BeginAsync();
        var data = await dal.GetStatisticsAsync(start, end, includeBackEntered)
            ?? throw new Csla.Security.SecurityException("Reports are for Directors and Reporters.");
        LoadProperty(FromProperty, from.Date);
        LoadProperty(ToProperty, to.Date);
        LoadProperty(MinCountProperty, data.MinCount);
        LoadProperty(IncludesBackEnteredProperty, includeBackEntered);
        LoadProperty(TablesProperty, await tablesPortal.FetchChildAsync(data.Counts, data.MinCount));
        await audit.WriteAccessAsync(new AccessLogEntry(forExport ? AccessAction.Export : AccessAction.Report, RecordType: "statistics",
            Detail: $"statistics report {start:yyyy-MM-dd} to {end:yyyy-MM-dd}{(includeBackEntered ? "" : ", without paper records")}"));
        await session.CommitAsync();
    }

    /// <summary>The report as CSV (RFC 4180): a first line when paper records were left out (HIST-3),
    /// then one line per count, hidden counts as shown.</summary>
    public string ToCsv()
    {
        var csv = new StringBuilder("Table,Row,Column,Count\r\n");
        // HIST-3: said in the file itself, not only in its name.
        if (!IncludesBackEntered)
            csv.Append("\"Records entered from paper\",\"Left out\",,\r\n");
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
    private void FetchChild(TagCountData data, string value)
    {
        LoadProperty(PathProperty, data.Path);
        LoadProperty(DepthProperty, data.Depth);
        LoadProperty(ValueProperty, value);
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
    private async Task Fetch(DateTime from, DateTime to, string mode, bool includeBackEntered, bool forExport, [Inject] IReportDal dal,
        [Inject] IAuditDal audit, [Inject] IDalSessionFactory sessions, [Inject] IChildDataPortal<TagCountInfo> childPortal)
    {
        var (start, end) = ReportPeriod.Check(from, to);
        if (mode is not (TagReportModes.AtClosure or TagReportModes.AnyTime))
            throw new ArgumentException("Choose tags at closure or any time.", nameof(mode));
        await using var session = await sessions.BeginAsync();
        var data = await dal.GetTagCountsAsync(start, end, mode, includeBackEntered)
            ?? throw new Csla.Security.SecurityException("Reports are for Directors and Reporters.");
        var hidden = TagSuppression.Suppress(data.Tags, data.MinCount);
        using (LoadListMode)
        {
            foreach (var tag in data.Tags)
                Add(await childPortal.FetchChildAsync(tag, SmallCounts.Show(tag.Count, data.MinCount, hidden.Contains(tag.TagId))));
        }
        IsReadOnly = true;
        await audit.WriteAccessAsync(new AccessLogEntry(forExport ? AccessAction.Export : AccessAction.Report, RecordType: "statistics",
            Detail: $"tag report ({mode}) {start:yyyy-MM-dd} to {end:yyyy-MM-dd}{(includeBackEntered ? "" : ", without paper records")}"));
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

/// <summary>
/// RPT-5 for the tag report: a tag's small count is hidden, and so that it can't be worked out
/// from the tag above it, a parent with exactly one hidden child withholds its next smallest
/// child, or the parent itself when no other child has a count. Repeated up the tree.
/// </summary>
public static class TagSuppression
{
    public static HashSet<Guid> Suppress(IReadOnlyList<TagCountData> tags, int min)
    {
        ArgumentNullException.ThrowIfNull(tags);
        var hidden = tags.Where(t => SmallCounts.IsSmall(t.Count, min)).Select(t => t.TagId).ToHashSet();
        var children = tags.Where(t => t.ParentId is not null).GroupBy(t => t.ParentId!.Value).ToDictionary(g => g.Key, g => g.ToList());
        var byId = tags.ToDictionary(t => t.TagId);
        bool changed;
        do
        {
            changed = false;
            foreach (var (parentId, kids) in children)
            {
                if (kids.Count(k => hidden.Contains(k.TagId)) != 1)
                    continue;
                var next = kids.Where(k => !hidden.Contains(k.TagId) && k.Count > 0).OrderBy(k => k.Count).ThenBy(k => k.Path, StringComparer.Ordinal).FirstOrDefault();
                if (next is not null)
                    changed |= hidden.Add(next.TagId);
                else if (byId.TryGetValue(parentId, out var parent) && parent.Count > 0)
                    changed |= hidden.Add(parentId);
            }
        }
        while (changed);
        return hidden;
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
        if (end > start.AddYears(10))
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
        ReportTables.InterpretersByLanguage, ReportTables.TaskTimeliness,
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
        (ReportTables.TaskTimeliness, "on_time") => "Done on time (in the period)",
        (ReportTables.TaskTimeliness, "late") => "Done late (in the period)",
        (ReportTables.TaskTimeliness, "overdue") => "Open and overdue (today)",
        _ => row,
    };
}

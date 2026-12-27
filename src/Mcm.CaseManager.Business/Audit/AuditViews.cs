using System.Globalization;
using System.Text.Json;
using Csla;
using Csla.Rules;
using Csla.Rules.CommonRules;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.Audit;

/// <summary>One field of one change, in plain language (AUD-6).</summary>
[CslaImplementProperties]
public partial class HistoryEntryInfo : ReadOnlyBase<HistoryEntryInfo>
{
    /// <summary>The change-log entry this field belongs to; entries group a change's fields.</summary>
    public partial long EntryId { get; private set; }
    public partial DateTimeOffset At { get; private set; }
    public partial string Who { get; private set; }

    /// <summary>"Added", "Changed" or "Removed", with what (for example "Changed alias").</summary>
    public partial string What { get; private set; }
    public partial string? Field { get; private set; }
    public partial string? OldValue { get; private set; }
    public partial string? NewValue { get; private set; }

    [FetchChild]
    private void FetchChild(HistoryLine line)
    {
        LoadProperty(EntryIdProperty, line.EntryId);
        LoadProperty(AtProperty, line.At);
        LoadProperty(WhoProperty, line.Who);
        LoadProperty(WhatProperty, line.What);
        LoadProperty(FieldProperty, line.Field);
        LoadProperty(OldValueProperty, line.OldValue);
        LoadProperty(NewValueProperty, line.NewValue);
    }
}

/// <summary>
/// A record's History view (AUD-6): every change to it and to the rows that belong to it
/// (aliases, contact methods, detail tabs, links), oldest first. Anyone who can see the record
/// sees its history; opening it is access-logged.
/// </summary>
[DataPortalExtensions(Prefix = "Portal")]
public partial class RecordHistory : ReadOnlyListBase<RecordHistory, HistoryEntryInfo>
{
    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(RecordHistory), new IsInRole(AuthorizationActions.GetObject, McmRoles.RecordRoles));

    [Fetch]
    private async Task Fetch(string kind, Guid id, [Inject] IAuditReportDal dal, [Inject] IAuditDal audit,
        [Inject] IChildDataPortal<HistoryEntryInfo> childPortal)
    {
        var entries = await dal.GetHistoryAsync(HistoryKinds.Check(kind), id);
        if (entries is null)
        {
            await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.AccessDenied, RecordType: kind, RecordIds: [id],
                Detail: "history: not found or not visible"));
            throw new RecordNotFoundException("This record doesn't exist, or you can't see it.");
        }
        var lines = HistoryText.Lines(entries, kind, out var ids);
        var labels = await dal.GetLabelsAsync(ids);
        using (LoadListMode)
        {
            foreach (var line in lines)
                Add(await childPortal.FetchChildAsync(line with
                {
                    OldValue = HistoryText.Resolve(line.OldValue, labels),
                    NewValue = HistoryText.Resolve(line.NewValue, labels),
                }));
        }
        IsReadOnly = true;
        await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.View, RecordType: kind, RecordIds: [id], Detail: "history"));
    }
}

/// <summary>A history line before it becomes a <see cref="HistoryEntryInfo"/>.</summary>
public sealed record HistoryLine(long EntryId, DateTimeOffset At, string Who, string What, string? Field, string? OldValue, string? NewValue);

/// <summary>Who opened, viewed or downloaded something (AUD-6).</summary>
[CslaImplementProperties]
public partial class AccessEntryInfo : ReadOnlyBase<AccessEntryInfo>
{
    public partial DateTimeOffset At { get; private set; }
    public partial string Who { get; private set; }
    public partial string What { get; private set; }

    [FetchChild]
    private void FetchChild(AccessEntryData data)
    {
        LoadProperty(AtProperty, data.At);
        LoadProperty(WhoProperty, data.UserName ?? "(unknown user)");
        LoadProperty(WhatProperty, AuditText.Action(data.Action, data.Detail));
    }
}

/// <summary>Who has viewed a record, newest first (AUD-6; Directors). Itself access-logged as a report.</summary>
[DataPortalExtensions(Prefix = "Portal")]
public partial class RecordViewers : ReadOnlyListBase<RecordViewers, AccessEntryInfo>
{
    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(RecordViewers), new IsInRole(AuthorizationActions.GetObject, McmRoles.Director));

    [Fetch]
    private async Task Fetch(string kind, Guid id, [Inject] IAuditReportDal dal, [Inject] IAuditDal audit,
        [Inject] IChildDataPortal<AccessEntryInfo> childPortal)
    {
        var rows = await dal.GetViewersAsync(HistoryKinds.Check(kind), id);
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
        await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.Report, RecordType: kind, RecordIds: [id], Detail: "who viewed"));
    }
}

/// <summary>A row of an audit search or access report.</summary>
[CslaImplementProperties]
public partial class AuditRowInfo : ReadOnlyBase<AuditRowInfo>
{
    /// <summary>"change" or "access".</summary>
    public partial string Log { get; private set; }
    public partial long Id { get; private set; }
    public partial DateTimeOffset At { get; private set; }
    public partial string Who { get; private set; }
    public partial string What { get; private set; }
    public partial string? Subject { get; private set; }

    /// <summary>The record ids, comma-separated (a search lists the records it showed).</summary>
    public partial string RecordIds { get; private set; }
    public partial Guid? CaseId { get; private set; }
    public partial string? Detail { get; private set; }

    [FetchChild]
    private void FetchChild(AuditSearchRowData data)
    {
        LoadProperty(LogProperty, data.Log);
        LoadProperty(IdProperty, data.Id);
        LoadProperty(AtProperty, data.At);
        LoadProperty(WhoProperty, data.UserName ?? "(no user)");
        LoadProperty(WhatProperty, data.Log == "change" ? AuditText.Operation(data.What) : AuditText.Action(data.What, null));
        LoadProperty(SubjectProperty, data.Log == "change" ? AuditText.Table(data.Subject) : data.Subject);
        LoadProperty(RecordIdsProperty, string.Join(", ", data.RecordIds));
        LoadProperty(CaseIdProperty, data.CaseId);
        LoadProperty(DetailProperty, data.Log == "change" && data.Detail is { } fields
            ? "Fields: " + string.Join(", ", fields.Split(", ").Select(AuditText.Field))
            : data.Detail);
    }
}

/// <summary>
/// The audit search (AUD-4; Directors and the Administrator): both logs by user, record, action
/// and date, newest first. Change rows name the changed fields, never their values, so the
/// Administrator sees no client data. The search is itself access-logged.
/// </summary>
[DataPortalExtensions(Prefix = "Portal")]
public partial class AuditSearch : ReadOnlyListBase<AuditSearch, AuditRowInfo>
{
    public const int Limit = 300;

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(AuditSearch),
            new IsInRole(AuthorizationActions.GetObject, McmRoles.Director, McmRoles.Administrator));

    /// <param name="log">"change", "access", or empty for both.</param>
    /// <param name="userId">A user, or <see cref="Guid.Empty"/>.</param>
    /// <param name="recordId">A record (or case) id, or <see cref="Guid.Empty"/>.</param>
    /// <param name="action">An access action or change operation, or empty.</param>
    /// <param name="from">First day (America/Chicago, yyyy-MM-dd), or empty.</param>
    /// <param name="to">Last day, inclusive, or empty.</param>
    [Fetch]
    private async Task Fetch(string log, Guid userId, Guid recordId, string action, string from, string to,
        [Inject] IAuditReportDal dal, [Inject] IAuditDal audit, [Inject] IChildDataPortal<AuditRowInfo> childPortal)
    {
        var criteria = new AuditSearchCriteria(
            log is "change" or "access" ? log : null, Nullable(userId), Nullable(recordId), AuditText.CheckAction(action),
            AuditText.DayStart(from), AuditText.DayEnd(to), Limit);
        var rows = await dal.SearchAsync(criteria);
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
        await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.Search, RecordType: "audit",
            Detail: $"audit search: log={log}; user={userId}; record={recordId}; action={action}; from={from}; to={to}; rows={rows.Count}"));
    }

    internal static Guid? Nullable(Guid id) => id == Guid.Empty ? null : id;
}

/// <summary>
/// The access report for a person, an inquiry or a case (AUD-9; Directors): everyone who viewed or did
/// anything with it, its activities, tasks and files, in date order. Itself access-logged.
/// </summary>
[DataPortalExtensions(Prefix = "Portal")]
public partial class RecordAccessReport : ReadOnlyListBase<RecordAccessReport, AuditRowInfo>
{
    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(RecordAccessReport), new IsInRole(AuthorizationActions.GetObject, McmRoles.Director));

    [Fetch]
    private async Task Fetch(string kind, Guid id, Guid userId, string from, string to,
        [Inject] IAuditReportDal dal, [Inject] IAuditDal audit, [Inject] IChildDataPortal<AuditRowInfo> childPortal)
    {
        var rows = await dal.GetRecordAccessReportAsync(kind, id, AuditText.DayStart(from), AuditText.DayEnd(to),
            AuditSearch.Nullable(userId));
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
        await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.Report, RecordType: kind, RecordIds: [id],
            Detail: $"access report: user={userId}; from={from}; to={to}"));
    }
}

/// <summary>One sign-in session (AUD-10).</summary>
[CslaImplementProperties]
public partial class SignInInfo : ReadOnlyBase<SignInInfo>
{
    public partial Guid? UserId { get; private set; }
    public partial string Who { get; private set; }
    public partial DateTimeOffset SignedInAt { get; private set; }
    public partial DateTimeOffset? EndedAt { get; private set; }

    /// <summary>"Signed out", "Timed out", or null while the session may still be open.</summary>
    public partial string? HowEnded { get; private set; }
    public partial string? Device { get; private set; }

    public TimeSpan? Duration => EndedAt is { } end ? end - SignedInAt : null;

    [FetchChild]
    private void FetchChild(SignInSessionData data)
    {
        LoadProperty(UserIdProperty, data.UserId);
        LoadProperty(WhoProperty, data.UserName ?? "(unknown user)");
        LoadProperty(SignedInAtProperty, data.SignedInAt);
        LoadProperty(EndedAtProperty, data.EndedAt);
        LoadProperty(HowEndedProperty, data.EndedBy switch
        {
            AccessAction.SignOut => "Signed out",
            AccessAction.SessionTimeout => "Timed out",
            _ => null,
        });
        LoadProperty(DeviceProperty, data.Device);
    }
}

/// <summary>Sign-in history (AUD-10; Directors), newest first. Itself access-logged.</summary>
[DataPortalExtensions(Prefix = "Portal")]
public partial class SignInHistory : ReadOnlyListBase<SignInHistory, SignInInfo>
{
    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(SignInHistory), new IsInRole(AuthorizationActions.GetObject, McmRoles.Director));

    [Fetch]
    private async Task Fetch(Guid userId, string from, string to, [Inject] IAuditReportDal dal, [Inject] IAuditDal audit,
        [Inject] IChildDataPortal<SignInInfo> childPortal)
    {
        var rows = await dal.GetSignInsAsync(AuditSearch.Nullable(userId), AuditText.DayStart(from), AuditText.DayEnd(to));
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
        await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.Report, RecordType: "sign-in",
            Detail: $"sign-in history: user={userId}; from={from}; to={to}"));
    }
}

/// <summary>Plain-language names for audit entries.</summary>
public static class AuditText
{
    public static readonly IReadOnlyList<(string Value, string Display)> Actions =
    [
        (AccessAction.View, "Opened"),
        (AccessAction.ViewFile, "Viewed a file"),
        (AccessAction.Download, "Downloaded a file"),
        (AccessAction.Search, "Searched"),
        (AccessAction.CaseLookup, "Case lookup"),
        (AccessAction.Report, "Ran a report"),
        (AccessAction.Export, "Exported"),
        (AccessAction.SignIn, "Signed in"),
        (AccessAction.SignOut, "Signed out"),
        (AccessAction.SessionTimeout, "Session timed out"),
        (AccessAction.AccessDenied, "Was refused"),
        (AccessAction.SignInRefused, "Sign-in refused"),
        (AccessAction.AccessRequest, "Requested access"),
        (AccessAction.AccessCodeWrong, "Wrong access code"),
        (AccessAction.SecondFactorWrong, "Wrong second-factor code"),
        ("insert", "Added (change)"),
        ("update", "Changed (change)"),
        ("delete", "Removed (change)"),
    ];

    public static string? CheckAction(string? action)
        => string.IsNullOrEmpty(action) ? null
            : Actions.Any(a => a.Value == action) ? action
            : throw new ArgumentException("There is no such action.", nameof(action));

    public static string Action(string action, string? detail)
    {
        var name = Actions.FirstOrDefault(a => a.Value == action).Display ?? action;
        return detail == "history" ? "Opened the history" : name;
    }

    public static string Operation(string operation) => operation switch
    {
        "insert" => "Added",
        "update" => "Changed",
        "delete" => "Removed",
        _ => operation,
    };

    private static readonly Dictionary<string, string> Tables = new(StringComparer.Ordinal)
    {
        ["mcm.person"] = "person",
        ["mcm.person_alias"] = "alias",
        ["mcm.person_vehicle"] = "vehicle",
        ["mcm.person_relationship"] = "relationship",
        ["mcm.person_merge"] = "merge of another record into this one",
        ["mcm.related_case"] = "related case link",
        ["mcm.pep"] = "PEP designation",
        ["mcm.pep_request"] = "request to designate a PEP",
        ["mcm.pep_link"] = "PEP turning up again",
        ["mcm.pep_record"] = "outside record (PEP file)",
        ["mcm.pep_record_person"] = "person involved in an outside record",
        ["mcm.pep_note"] = "note on the PEP file",
        ["mcm.pep_summary"] = "PEP file summary",
        ["mcm.pep_highlight"] = "highlight on the consolidated PEP file",
        ["mcm.person_language"] = "language",
        ["mcm.contact_method"] = "contact method",
        ["mcm.organization"] = "organization",
        ["mcm.professional_type"] = "professional type (list entry)",
        ["mcm.person_organization"] = "organization connection",
        ["mcm.professional_note"] = "professional note",
        ["mcm.inquiry"] = "inquiry",
        ["mcm.inquiry_status_history"] = "status",
        ["mcm.inquiry_help_request"] = "help request details",
        ["mcm.inquiry_tip"] = "tip details",
        ["mcm.inquiry_intake_form"] = "intake form",
        ["mcm.inquiry_intake_contact"] = "permitted contact on the intake form",
        ["mcm.activity"] = "activity",
        ["mcm.referral"] = "referral",
        ["mcm.referral_status_history"] = "referral status",
        ["mcm.task"] = "task",
        ["mcm.document"] = "file",
        ["mcm.document_link"] = "file link",
        ["mcm.document_chunk"] = "file contents",
        ["mcm.tag"] = "tag",
        ["mcm.person_affiliation"] = "position",
        ["mcm.person_skill"] = "skill",
        ["mcm.affiliation_type"] = "position type",
        ["mcm.skill"] = "skill (list entry)",
        ["mcm.person_training"] = "training",
        ["mcm.training_type"] = "training (list entry)",
        ["mcm.position_requirement"] = "position minimum",
        ["mcm.person_screening"] = "screening",
        ["mcm.screening_type"] = "screening (list entry)",
        ["mcm.person_reference"] = "reference",
        ["mcm.person_incident"] = "incident or reprimand",
        ["mcm.incident_type"] = "incident type (list entry)",
        ["mcm.person_milestone"] = "milestone",
        ["mcm.milestone_type"] = "milestone type (list entry)",
        ["mcm.time_type"] = "kind of volunteer time (list entry)",
        ["mcm.case_task_template"] = "standard case task (list entry)",
        ["mcm.retention_policy"] = "retention period",
        ["mcm.legal_hold"] = "legal hold",
        ["mcm.destruction"] = "destruction under the retention policy",
        ["mcm.case_statistic"] = "statistics record of a reduced case",
        ["mcm.case_statistic_count"] = "statistics count of a reduced case, inquiry or tip",
        ["mcm.time_entry"] = "volunteer hours",
        ["mcm.setting"] = "setting",
    };

    public static string? Table(string? table)
        => table is null ? null : Tables.TryGetValue(table, out var name) ? name : table.Replace("mcm.", "", StringComparison.Ordinal).Replace('_', ' ');

    private static readonly Dictionary<string, string> Fields = new(StringComparer.Ordinal)
    {
        ["given_name"] = "Given name",
        ["family_name"] = "Family name",
        ["dob"] = "Date of birth",
        ["owner_user_id"] = "Who does it",
        ["due_on"] = "Due",
        ["type_id"] = "Type",
        ["language_id"] = "Language",
        ["received_at"] = "Received",
        ["occurred_at"] = "When",
        ["recorded_by"] = "Recorded by",
        ["follow_up_user_id"] = "Follow-up by",
        ["subject_person_id"] = "About",
        ["caller_person_id"] = "Caller",
        ["person_id"] = "Person",
        ["inquiry_id"] = "Inquiry",
        ["case_id"] = "Case",
        ["document_id"] = "File",
        ["linked_by"] = "Linked by",
        ["uploaded_by"] = "Uploaded by",
        ["completed_by"] = "Completed by",
        ["created_by_user"] = "Created by",
        ["sha256"] = "Fingerprint (SHA-256)",
        ["size_bytes"] = "Size (bytes)",
        ["affiliation_type_id"] = "Position",
        ["skill_id"] = "Skill",
        ["started_on"] = "From",
        ["ended_on"] = "To",
        ["is_team"] = "Team position",
        ["training_type_id"] = "Training or certification",
        ["completed_on"] = "Completed",
        ["expires_on"] = "Expires",
        ["certificate_number"] = "Certificate number",
        ["issuer"] = "Issued by",
        ["validity_months"] = "Standard validity (months)",
        ["template_id"] = "Standard task",
        ["event"] = "Made when the case",
        ["due_days"] = "Due after (days)",
        ["record_kind"] = "Kind of record",
        ["closing_category_id"] = "Closing category",
        ["years"] = "Years",
        ["placed_by"] = "Placed by",
        ["placed_at"] = "Placed",
        ["released_by"] = "Released by",
        ["released_at"] = "Released",
        ["release_reason"] = "Why released",
        ["destroyed"] = "Destroyed under the retention policy",
        ["approved_by"] = "Approved by",
        ["approved_at"] = "Approved",
        ["records"] = "Records",
        ["screening_type_id"] = "Screening",
        ["provider"] = "Run by",
        ["requested_on"] = "Requested",
        ["expiry_reason"] = "Why the expiry differs",
        ["referee_name"] = "Referee",
        ["received_on"] = "Received",
        ["checked_by"] = "Checked by",
        ["checked_on"] = "Checked",
        ["team_kind"] = "Team record kind",
        ["team_record_id"] = "Team record",
        ["incident_type_id"] = "Type",
        ["milestone_type_id"] = "Milestone",
        ["occurred_on"] = "Date",
        ["reported_by"] = "Reported by",
        ["action_taken"] = "Action taken",
        ["follow_up"] = "Follow-up and resolution",
        ["resolved_on"] = "Resolved",
        ["informed_on"] = "Member told",
        ["acknowledged_on"] = "Member acknowledged",
        ["person_organization_id"] = "Work contact for",
        ["interpreter_used"] = "Interpreter used",
        ["interpreter_language_id"] = "Language interpreted",
        ["interpreter_person_id"] = "Interpreter (team member)",
        ["interpreter_name"] = "Interpreter (outside)",
        ["agency_organization_id"] = "Passed to (agency)",
        ["agency_person_id"] = "Person spoken to",
        ["agency_method"] = "How it was passed on",
        ["agency_reference"] = "Agency's reference number",
        ["from_on"] = "From",
        ["to_on"] = "To",
        ["contact_person_id"] = "Contact",
        ["referral_id"] = "Referral",
        ["referred_on"] = "Date referred",

    };

    /// <summary>A column's name in words: "given_name" → "Given name".</summary>
    public static string Field(string column)
    {
        if (Fields.TryGetValue(column, out var name))
            return name;
        var words = column.EndsWith("_id", StringComparison.Ordinal) ? column[..^3] : column;
        words = words.Replace('_', ' ');
        return words.Length == 0 ? column : char.ToUpperInvariant(words[0]) + words[1..];
    }

    /// <summary>The start of a day in America/Chicago, from "yyyy-MM-dd"; null when blank.</summary>
    public static DateTimeOffset? DayStart(string? day) => ParseDay(day) is { } date ? McmTime.StartOfDay(date) : null;

    /// <summary>The end of a day (the next local midnight, so a daylight-saving day is 23 or 25 hours).</summary>
    public static DateTimeOffset? DayEnd(string? day) => ParseDay(day) is { } date ? McmTime.StartOfDay(date.AddDays(1)) : null;

    private static DateOnly? ParseDay(string? day)
    {
        if (string.IsNullOrWhiteSpace(day))
            return null;
        if (!DateOnly.TryParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            throw new ArgumentException("A date is written yyyy-MM-dd.", nameof(day));
        return date;
    }
}

/// <summary>Turns change-log entries into History lines.</summary>
public static class HistoryText
{
    /// <summary>Row stamps and keys that say nothing a reader needs.</summary>
    private static readonly HashSet<string> Hidden = new(StringComparer.Ordinal)
    {
        "id", "created_at", "created_by", "updated_at", "updated_by",
    };

    /// <summary>The column that ties a child row to the record whose history is shown (not worth repeating).</summary>
    public static string? ParentColumn(string kind) => kind switch
    {
        HistoryKinds.Person => "person_id",
        HistoryKinds.Inquiry => "inquiry_id",
        HistoryKinds.Document => "document_id",
        HistoryKinds.Case => "case_id",
        HistoryKinds.Referral => "referral_id",
        _ => null,
    };

    private const string IdMarker = "\u0001id:";

    public static IReadOnlyList<HistoryLine> Lines(IReadOnlyList<ChangeEntryData> entries, string kind, out HashSet<Guid> ids)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var lines = new List<HistoryLine>();
        ids = [];
        foreach (var e in entries)
        {
            var who = e.UserName ?? $"System ({e.DbLogin})";
            var what = $"{AuditText.Operation(e.Operation)} {AuditText.Table(e.Table)}{(e.FromMerged ? " (on the merged record)" : "")}";
            var oldValues = Parse(e.OldValues);
            var newValues = Parse(e.NewValues);
            var fields = (e.Operation == "delete" ? oldValues.Keys : newValues.Keys)
                .Where(k => !Hidden.Contains(k) && (k != ParentColumn(kind) || Moved(e.Operation, oldValues, newValues, k)))
                .OrderBy(k => k, StringComparer.Ordinal)
                .ToList();
            var added = 0;
            foreach (var field in fields)
            {
                var before = oldValues.TryGetValue(field, out var o) ? Format(o, ids) : null;
                var after = newValues.TryGetValue(field, out var n) ? Format(n, ids) : null;
                if (e.Operation != "update" && before is null && after is null)
                    continue;
                lines.Add(new HistoryLine(e.Id, e.At, who, what, AuditText.Field(field), before, after));
                added++;
            }
            if (added == 0)
                lines.Add(new HistoryLine(e.Id, e.At, who, what, null, null, null));
        }
        return lines;
    }

    /// <summary>A row moved to another parent (as a merge does, PER-6): the parent key is worth showing then.</summary>
    private static bool Moved(string operation, Dictionary<string, JsonElement> oldValues, Dictionary<string, JsonElement> newValues, string key)
        => operation == "update" && oldValues.TryGetValue(key, out var o) && newValues.TryGetValue(key, out var n)
           && o.ToString() != n.ToString();

    /// <summary>Puts names in place of the ids <see cref="Lines"/> marked.</summary>
    public static string? Resolve(string? value, IReadOnlyDictionary<Guid, string> labels)
    {
        if (value is null || !value.Contains(IdMarker, StringComparison.Ordinal))
            return value;
        var parts = value.Split(", ").Select(p =>
        {
            if (!p.StartsWith(IdMarker, StringComparison.Ordinal))
                return p;
            var id = Guid.Parse(p[IdMarker.Length..]);
            return labels.TryGetValue(id, out var label) ? label : "(another record)";
        });
        return string.Join(", ", parts);
    }

    private static Dictionary<string, JsonElement> Parse(string? json)
    {
        if (string.IsNullOrEmpty(json))
            return [];
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone(), StringComparer.Ordinal);
    }

    private static string? Format(JsonElement value, HashSet<Guid> ids) => value.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        JsonValueKind.True => "Yes",
        JsonValueKind.False => "No",
        JsonValueKind.Number => value.GetRawText(),
        JsonValueKind.Array => string.Join(", ", value.EnumerateArray().Select(v => Format(v, ids)).OfType<string>()) is { Length: > 0 } list ? list : null,
        JsonValueKind.String => FormatText(value.GetString()!, ids),
        _ => value.GetRawText(),
    };

    private static string FormatText(string text, HashSet<Guid> ids)
    {
        if (Guid.TryParseExact(text, "D", out var id))
        {
            ids.Add(id);
            return IdMarker + id;
        }
        // Timestamps (with a time zone) are shown in Minnesota time; plain dates stay as they are.
        if (text.Length > 10 && text[10] == 'T'
            && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at))
            return McmTime.ToLocal(at).ToString("M/d/yyyy h:mm tt", CultureInfo.InvariantCulture);
        if (text.Length == 10 && DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            return day.ToString("M/d/yyyy", CultureInfo.InvariantCulture);
        return text;
    }
}

/// <summary>Every user, for the report filters (Directors and the Administrator).</summary>
[DataPortalExtensions(Prefix = "Portal")]
public partial class AuditUserList : ReadOnlyListBase<AuditUserList, Inquiries.LookupInfo>
{
    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(AuditUserList),
            new IsInRole(AuthorizationActions.GetObject, McmRoles.Director, McmRoles.Administrator));

    [Fetch]
    private async Task Fetch([Inject] IAuditReportDal dal, [Inject] IChildDataPortal<Inquiries.LookupInfo> childPortal)
    {
        var rows = await dal.ListUsersAsync();
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
    }
}

using System.Globalization;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.People;

/// <summary>One dated line on a PEP file's combined timeline (PEP-8).</summary>
/// <param name="Href">Where it opens, when the user may open it.</param>
public sealed record PepTimelineEntry(DateOnly On, string What, string? Href);

/// <summary>
/// PEP-8: the file's combined timeline, newest first, built only from what the file already shows
/// this user (designations, linked cases opening and closing, inquiries, dated outside records,
/// notes), so it reveals nothing the file doesn't. Undated outside records are left off. A case
/// closed and reopened shows each change.
/// </summary>
public static class PepTimeline
{
    public static IReadOnlyList<PepTimelineEntry> Build(PepFile file, IEnumerable<PepRecordInfo>? records, IEnumerable<PepNoteInfo>? notes)
    {
        ArgumentNullException.ThrowIfNull(file);
        var entries = new List<(PepTimelineEntry Entry, DateTime Sort)>();
        void Add(DateTime utc, string what, string? href)
            => entries.Add((new PepTimelineEntry(McmTime.LocalDate(new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc))), what, href), utc));

        foreach (var d in file.Designations)
        {
            Add(d.DesignatedAt, "Designated a PEP", null);
            if (d.ClosedAt is { } closed)
                Add(closed, "Designation closed", null);
        }
        foreach (var c in file.Cases)
        {
            var href = c.CanOpen ? $"cases/{c.CaseId}" : null;
            Add(c.OpenedAt, $"Case {c.Number} opened", href);
            var changes = file.CaseStatusChanges.Where(h => h.CaseId == c.CaseId).OrderBy(h => h.ChangedAt).ToList();
            var closedSoFar = false;
            foreach (var h in changes)
            {
                // A reopening with no closing before it (one imported without its history) is
                // left off rather than shown without the closing it undid.
                if (!h.Closed && !closedSoFar)
                    continue;
                closedSoFar = h.Closed;
                Add(h.ChangedAt, h.Closed ? $"Case {c.Number} closed" : $"Case {c.Number} reopened", href);
            }
            // The current closing, when no recorded change matches it (imported, or a case the user can't open).
            if (c.ClosedAt is { } closed && !changes.Any(h => h.Closed && Math.Abs((h.ChangedAt - closed).TotalMinutes) < 1))
                Add(closed, $"Case {c.Number} closed", href);
        }
        foreach (var i in file.Inquiries)
            Add(i.ReceivedAt, $"Inquiry {i.Number} received ({i.Type})", $"inquiries/{i.InquiryId}");
        foreach (var r in records ?? [])
        {
            if (r.RecordDate is not { } on)
                continue;
            // A date with no time: sorted as the start of that day, and shown as that date.
            var what = r.LegalStatus is null
                ? $"Outside record: {PepRecordText.Kind(r.Kind)}"
                : $"Outside record: {PepRecordText.Kind(r.Kind)} ({PepRecordText.LegalStatus(r.LegalStatus)})";
            entries.Add((new PepTimelineEntry(DateOnly.FromDateTime(on), what, $"pep-records/{r.Id}"), on.Date));
        }
        foreach (var n in notes ?? [])
            Add(n.WrittenAt, $"Note: {n.Title}", $"pep-notes/{n.Id}");

        return [.. entries.OrderByDescending(e => e.Entry.On).ThenByDescending(e => e.Sort).Select(e => e.Entry)];
    }

    public static string Date(DateOnly on) => on.ToString("M/d/yyyy", CultureInfo.InvariantCulture);
}

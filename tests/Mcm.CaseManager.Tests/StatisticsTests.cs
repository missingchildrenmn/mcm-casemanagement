using Dapper;
using Mcm.CaseManager.Business.Reports;
using Mcm.CaseManager.Dal;
using static Mcm.CaseManager.Tests.PeopleTests;

namespace Mcm.CaseManager.Tests;

/// <summary>Aggregate reports (RPT-1 to RPT-6) and small-count suppression (RPT-5).</summary>
[TestClass]
public sealed class StatisticsTests
{
    [TestMethod]
    public void ASingleSmallCountTakesTheNextSmallestWithIt()
    {
        // One way: 1 is small; with the total shown it could be worked out, so 5 goes too.
        var hidden = SmallCounts.Suppress([("a", "", 7), ("b", "", 1), ("c", "", 0), ("d", "", 5)], 3);
        CollectionAssert.AreEqual(new[] { false, true, false, true }, hidden);
        Assert.AreEqual("–", SmallCounts.Show(5, 3, hidden[3]));
        Assert.AreEqual("<3", SmallCounts.Show(1, 3, hidden[1]));
        // Two small counts already hide each other; 0 is shown.
        CollectionAssert.AreEqual(new[] { true, true, false }, SmallCounts.Suppress([("a", "", 1), ("b", "", 2), ("c", "", 0)], 3));
        // Two way: rows and columns are checked until nothing changes.
        var twoWay = SmallCounts.Suppress([("r1", "c1", 1), ("r1", "c2", 4), ("r2", "c1", 6), ("r2", "c2", 8)], 3);
        CollectionAssert.AreEqual(new[] { true, true, true, true }, twoWay);
    }

    [TestMethod]
    public void ASmallTagCantBeWorkedOutFromTheTagAboveIt()
    {
        Guid p = Guid.NewGuid(), a = Guid.NewGuid(), b = Guid.NewGuid(), q = Guid.NewGuid(), c = Guid.NewGuid();
        TagCountData[] tags =
        [
            new(p, null, "P", 1, 6), new(a, p, "P › A", 2, 1), new(b, p, "P › B", 2, 5),
            // Q's only counted child is small: Q itself is withheld (Q - 0 = the child).
            new(q, null, "Q", 1, 4), new(c, q, "Q › C", 2, 2), new(Guid.NewGuid(), q, "Q › D", 2, 0),
        ];
        var hidden = TagSuppression.Suppress(tags, 3);
        CollectionAssert.AreEquivalent(new[] { a, b, c, q }, hidden.ToArray());

        // A table with no total withholds nothing beyond its small counts.
        CollectionAssert.AreEqual(new[] { true, false, false },
            SmallCounts.Suppress([("on_time", "", 1), ("late", "", 10), ("overdue", "", 4)], 3, checkColumns: false));
    }

    /// <summary>Cases opened in a year no other test uses.</summary>
    private static async Task<int> BackdatedYearAsync(int cases, string category, int year)
    {
        await using var s = await TestDatabase.SessionsFor(null).BeginAsync();
        for (var i = 0; i < cases; i++)
            await s.Connection.ExecuteAsync(s.Command("""
                INSERT INTO mcm.case_file (number, opened_at, opening_category_id, current_category_id)
                SELECT @number, make_timestamptz(@year, 3, 1, 12, 0, 0, 'America/Chicago'), k.id, k.id
                  FROM mcm.case_category k WHERE k.name = @category
                """, new { number = "STAT-" + Guid.NewGuid().ToString("N")[..12], year, category }));
        await s.CommitAsync();
        return year;
    }

    [TestMethod]
    public async Task CountsAreHiddenWhenSmallAndOnlyForReportRoles()
    {
        var year = 1951;
        await BackdatedYearAsync(4, "Runaway", year);
        await BackdatedYearAsync(1, "Family abduction", year);
        var reporter = await TestData.CreateUserAsync("reporter");
        await using (var host = HostFor(await SignInAsync(reporter)))
        {
            var report = await host.GetDataPortal<StatisticsReport>().PortalFetchAsync(new DateTime(year, 1, 1), new DateTime(year, 12, 31), true, false);
            var opened = report.Tables.Single(t => t.Key == ReportTables.CasesOpenedByCategory);
            Assert.AreEqual("<3", opened.Rows.Single(r => r.Label == "Family abduction").Value);
            Assert.AreEqual("–", opened.Rows.Single(r => r.Label == "Runaway").Value, "Withheld, or 5 - 4 gives the family away.");
            Assert.AreEqual("0", opened.Rows.Single(r => r.Label == "Non-family abduction").Value);
            Assert.AreEqual("5", opened.Total);
            Assert.AreEqual("5", report.Tables.Single(t => t.Key == ReportTables.CasesOpenedByAge).Rows.Single(r => r.Label == "Not recorded").Value);
            Assert.IsFalse(report.Tables.Any(t => t.Key == "tips"), "Tips are rows of other tables, never repeated.");
            StringAssert.Contains(report.ToCsv(), "\"Cases opened, by opening category\",\"Family abduction\",\"\",\"<3\"");
        }
        var worker = await TestData.CreateUserAsync("case_worker");
        await using (var host = HostFor(await SignInAsync(worker)))
            await Assert.ThrowsExactlyAsync<Csla.Security.SecurityException>(async () =>
                await host.GetDataPortal<StatisticsReport>().PortalFetchAsync(new DateTime(year, 1, 1), new DateTime(year, 12, 31), true, false));

        // Every run is in the access log.
        await using var conn = await TestDatabase.OpenAsync(TestDatabase.AppConnectionString);
        Assert.IsTrue(await conn.ExecuteScalarAsync<bool>(
            "SELECT EXISTS (SELECT 1 FROM audit.access_log WHERE user_id = @reporter AND action = 'report' AND detail LIKE 'statistics report 1951-%')",
            new { reporter }));
    }

    [TestMethod]
    public async Task ACaseReducedToStatisticsCountsAsItDidWhenLive()
    {
        // RET-9: closed cases in 1957, each opened from an inquiry, with an activity (with an
        // interpreter), a referral, a done task and a tag. Their statistics records must give the
        // reports the same counts the cases do, with and without paper records. Three live ones, so
        // no count is hidden as small (RPT-5), and one entered from paper (closed on paper too).
        var year = 1957;
        var stem = Guid.NewGuid().ToString("N")[..8];
        var caseIds = new List<Guid>();
        var taskOwner = await TestData.CreateUserAsync("case_worker");
        await using (var s = await TestDatabase.SessionsFor(null).BeginAsync())
        {
            var tag = await s.Connection.ExecuteScalarAsync<Guid>(s.Command(
                "INSERT INTO mcm.tag (name) VALUES (@n) RETURNING id", new { n = "Reduced " + stem }));
            var org = await s.Connection.ExecuteScalarAsync<Guid>(s.Command(
                "INSERT INTO mcm.organization (name, kind) VALUES (@n, 'other') RETURNING id", new { n = "Synthetic agency " + stem }));
            for (var i = 0; i < 4; i++)
            {
            var caseId = await s.Connection.ExecuteScalarAsync<Guid>(s.Command("""
                INSERT INTO mcm.case_file (number, status, opened_at, closed_at, opening_category_id, current_category_id, closing_category_id, back_entered)
                SELECT @number, 'closed', make_timestamptz(@year, 2, 10, 12, 0, 0, 'America/Chicago'), make_timestamptz(@year, 5, 20, 12, 0, 0, 'America/Chicago'),
                       k.id, k.id, k.id, @paper
                  FROM mcm.case_category k WHERE k.name = 'Runaway'
                RETURNING id
                """, new { number = "STAT-" + Guid.NewGuid().ToString("N")[..12], year, paper = i == 3 }));
            caseIds.Add(caseId);
            await s.Connection.ExecuteAsync(s.Command("""
                WITH t AS (SELECT id FROM mcm.inquiry_type WHERE code = 'help_request'),
                i AS (INSERT INTO mcm.inquiry (number, received_at, type_id, first_type_id, channel, status, closed_at, back_entered)
                      SELECT @number, make_timestamptz(@year, 2, 9, 12, 0, 0, 'America/Chicago'), t.id, t.id, 'phone',
                             'closed', make_timestamptz(@year, 2, 10, 12, 0, 0, 'America/Chicago'), @paper FROM t RETURNING id)
                INSERT INTO mcm.intake (inquiry_id, assessed_at, decision, reason, case_id, recorded_by)
                SELECT i.id, make_timestamptz(@year, 2, 10, 11, 0, 0, 'America/Chicago'), 'accept', 'Synthetic.', @caseId, @owner FROM i;
                """, new { number = "SI-" + Guid.NewGuid().ToString("N")[..12], year, caseId, paper = i == 3, owner = taskOwner }));
            await s.Connection.ExecuteAsync(s.Command("""
                INSERT INTO mcm.case_tag (case_id, tag_id, added_at) VALUES (@caseId, @tag, make_timestamptz(@year, 2, 11, 12, 0, 0, 'America/Chicago'));
                INSERT INTO mcm.activity (case_id, type_id, occurred_at, interpreter_used, interpreter_language_id)
                SELECT @caseId, (SELECT id FROM mcm.activity_type WHERE NOT retired ORDER BY sort_order, name LIMIT 1),
                       make_timestamptz(@year, 3, 2, 12, 0, 0, 'America/Chicago'), true, (SELECT id FROM mcm.language ORDER BY sort_order, name LIMIT 1);
                INSERT INTO mcm.referral (case_id, organization_id, referred_on, status, recorded_by)
                SELECT @caseId, @org, make_date(@year, 3, 3), 'completed', NULL;
                INSERT INTO mcm.task (title, owner_user_id, case_id, due_on, status, completed_at)
                VALUES ('Synthetic follow-up', @owner, @caseId, make_date(@year, 3, 10), 'done', make_timestamptz(@year, 3, 9, 12, 0, 0, 'America/Chicago'));
                """, new { caseId, tag, year, org, owner = taskOwner }));
            }
            await s.CommitAsync();
        }
        var director = await TestData.CreateUserAsync("director");
        await using var host = HostFor(await SignInAsync(director));
        try
        {
        var from = new DateTime(year, 1, 1);
        var to = new DateTime(year, 12, 31);
        var reports = host.GetDataPortal<StatisticsReport>();
        var tagReports = host.GetDataPortal<TagReport>();
        var before = new[] { await reports.PortalFetchAsync(from, to, true, false), await reports.PortalFetchAsync(from, to, false, false) };
        async Task<string> TagCountsAsync()
        {
            var counts = new List<string>();
            foreach (var mode in new[] { TagReportModes.AtClosure, TagReportModes.AnyTime })
                foreach (var withPaper in new[] { true, false })
                    counts.Add((await tagReports.PortalFetchAsync(from, to, mode, withPaper, false)).Single(t => t.Path == "Reduced " + stem).Value);
            return string.Join(" ", counts);
        }
        Assert.AreEqual("4 3 4 3", await TagCountsAsync(), "At closure and any time, with and without the paper case.");

        await using (var owner = await TestDatabase.OpenAsync(TestDatabase.OwnerConnectionString))
            foreach (var caseId in caseIds)
                await owner.ExecuteAsync("SELECT mcm.case_statistic_build(@caseId)", new { caseId });
        await using (var owner = await TestDatabase.OpenAsync(TestDatabase.OwnerConnectionString))
        {
            await using var tx = await owner.BeginTransactionAsync();
            await owner.ExecuteAsync("SELECT mcm.case_statistic_build(@caseId)", new { caseId = caseIds[0] }, tx);
            await Assert.ThrowsExactlyAsync<Npgsql.PostgresException>(async () =>
                await owner.ExecuteAsync("SELECT mcm.case_statistic_build(@caseId)", new { caseId = caseIds[0] }, tx), "Once per case.");
            await tx.RollbackAsync();
        }
        await using (var owner = await TestDatabase.OpenAsync(TestDatabase.OwnerConnectionString))
        {
            // A tip attached to one case but opened another goes with neither alone.
            await using var tx = await owner.BeginTransactionAsync();
            var tip = await owner.ExecuteScalarAsync<Guid>("""
                WITH t AS (SELECT id FROM mcm.inquiry_type WHERE code = 'tip')
                INSERT INTO mcm.inquiry (number, received_at, type_id, first_type_id) SELECT @number, now(), t.id, t.id FROM t RETURNING id
                """, new { number = "ST-" + Guid.NewGuid().ToString("N")[..12] }, tx);
            await owner.ExecuteAsync("""
                INSERT INTO mcm.tip_case (inquiry_id, case_id, attached_by) VALUES (@tip, @a, @owner);
                """, new { tip, a = caseIds[0], owner = taskOwner }, tx);
            Assert.IsTrue(await owner.ExecuteScalarAsync<bool>("SELECT @tip IN (SELECT mcm.case_inquiries(@a))", new { tip, a = caseIds[0] }, tx));
            await owner.ExecuteAsync("DELETE FROM mcm.intake WHERE case_id = @b", new { b = caseIds[1] }, tx);
            await owner.ExecuteAsync("""
                INSERT INTO mcm.intake (inquiry_id, decision, reason, case_id, recorded_by) VALUES (@tip, 'accept', 'Synthetic.', @b, @owner)
                """, new { tip, b = caseIds[1], owner = taskOwner }, tx);
            Assert.IsFalse(await owner.ExecuteScalarAsync<bool>("SELECT @tip IN (SELECT mcm.case_inquiries(@a))", new { tip, a = caseIds[0] }, tx));
            Assert.IsFalse(await owner.ExecuteScalarAsync<bool>("SELECT @tip IN (SELECT mcm.case_inquiries(@b))", new { tip, b = caseIds[1] }, tx));
            await tx.RollbackAsync();
        }
        await using (var app = await TestDatabase.OpenAsync(TestDatabase.AppConnectionString))
            await Assert.ThrowsExactlyAsync<Npgsql.PostgresException>(async () =>
                await app.ExecuteAsync("SELECT mcm.case_statistic_build(@caseId)", new { caseId = caseIds[0] }), "Only the destruction procedure writes them.");

        // The case and its statistics record now both count: every table that counted the case doubles.
        var after = new[] { await reports.PortalFetchAsync(from, to, true, false), await reports.PortalFetchAsync(from, to, false, false) };
        foreach (var (key, run) in new[]
                 {
                     ReportTables.InquiriesByType, ReportTables.InquiriesByChannel, ReportTables.IntakeDecisions,
                     ReportTables.CasesOpenedByCategory, ReportTables.CasesClosedByCategory, ReportTables.CasesOpenedByAge,
                     ReportTables.CasesClosedByAge, ReportTables.ActivitiesByType, ReportTables.ReferralsByAgency,
                     ReportTables.ReferralsByStatus, ReportTables.InterpretersByLanguage, ReportTables.TaskTimeliness,
                 }.SelectMany(k => new[] { (k, 0), (k, 1) }))
        {
            // Overdue tasks are counted as they are now, across every test's records.
            static bool Overdue(string label) => label.Contains("verdue", StringComparison.Ordinal);
            static string Rows(StatisticsReport r, string key)
                => string.Join(", ", r.Tables.Single(t => t.Key == key).Rows.Where(x => x.Value != "0" && !Overdue(x.Label)).Select(x => $"{x.Label}={x.Value}"));
            static string Doubled(StatisticsReport r, string key)
                => string.Join(", ", r.Tables.Single(t => t.Key == key).Rows.Where(x => x.Value != "0" && !Overdue(x.Label))
                    .Select(x => $"{x.Label}={int.Parse(x.Value, System.Globalization.CultureInfo.InvariantCulture) * 2}"));
            var label = key + (run == 0 ? " with paper" : " without paper");
            Assert.AreNotEqual("", Rows(before[run], key), label);
            Assert.AreEqual(Doubled(before[run], key), Rows(after[run], key), label);
        }
        Assert.AreEqual("8 6 8 6", await TagCountsAsync());

        await using (var owner = await TestDatabase.OpenAsync(TestDatabase.OwnerConnectionString))
        {
            var rows = (await owner.QueryAsync<(DateOnly Opened, int Days, bool Paper, bool ClosedFromPaper, DateOnly? Entered)>(
                "SELECT opened_month, days_open, back_entered, closed_from_paper, entered_month FROM mcm.case_statistic WHERE closed_month = make_date(@year, 5, 1)",
                new { year })).ToList();
            Assert.AreEqual(4, rows.Count);
            Assert.IsTrue(rows.All(r => r.Opened == new DateOnly(year, 2, 1) && r.Days == 99), "Months and days open only.");
            Assert.AreEqual(1, rows.Count(r => r.Paper && r.ClosedFromPaper && r.Entered is not null));
            Assert.AreEqual(3, rows.Count(r => !r.Paper && !r.ClosedFromPaper && r.Entered is null));
        }
        }
        finally
        {
        await using (var owner = await TestDatabase.OpenAsync(TestDatabase.OwnerConnectionString))
        {
            await owner.ExecuteAsync("""
                DELETE FROM mcm.case_statistic_count WHERE statistic_id IN (SELECT id FROM mcm.case_statistic WHERE closed_month = make_date(@year, 5, 1));
                DELETE FROM mcm.case_statistic WHERE closed_month = make_date(@year, 5, 1);
                """, new { year });
        }
        }
    }

    [TestMethod]
    public async Task RecordsEnteredFromPaperCanBeLeftOut()
    {
        var year = 1953;
        await BackdatedYearAsync(4, "Runaway", year);
        await using (var s = await TestDatabase.SessionsFor(null).BeginAsync())
        {
            for (var i = 0; i < 3; i++)
                await s.Connection.ExecuteAsync(s.Command("""
                    INSERT INTO mcm.case_file (number, opened_at, opening_category_id, current_category_id, back_entered)
                    SELECT @number, make_timestamptz(@year, 4, 1, 12, 0, 0, 'America/Chicago'), k.id, k.id, true
                      FROM mcm.case_category k WHERE k.name = 'Runaway'
                    """, new { number = "STAT-" + Guid.NewGuid().ToString("N")[..12], year }));
            await s.CommitAsync();
        }
        // Activities and a tag on the paper cases go with them.
        var stem = Guid.NewGuid().ToString("N")[..8];
        await using (var s = await TestDatabase.SessionsFor(null).BeginAsync())
        {
            var tag = await s.Connection.ExecuteScalarAsync<Guid>(s.Command(
                "INSERT INTO mcm.tag (name) VALUES (@n) RETURNING id", new { n = "Paper report " + stem }));
            await s.Connection.ExecuteAsync(s.Command("""
                INSERT INTO mcm.activity (case_id, type_id, occurred_at)
                SELECT c.id, (SELECT id FROM mcm.activity_type WHERE NOT retired ORDER BY sort_order, name LIMIT 1),
                       make_timestamptz(@year, 4, 2, 12, 0, 0, 'America/Chicago')
                  FROM mcm.case_file c WHERE c.back_entered AND extract(year FROM c.opened_at) = @year
                """, new { year }));
            await s.Connection.ExecuteAsync(s.Command("""
                INSERT INTO mcm.case_tag (case_id, tag_id, added_at)
                SELECT c.id, @tag, make_timestamptz(@year, 4, 2, 12, 0, 0, 'America/Chicago')
                  FROM mcm.case_file c WHERE extract(year FROM c.opened_at) = @year AND c.number LIKE 'STAT-%'
                """, new { tag, year }));
            await s.CommitAsync();
        }
        var director = await TestData.CreateUserAsync("director");
        await using var host = HostFor(await SignInAsync(director));
        var portal = host.GetDataPortal<StatisticsReport>();

        var all = await portal.PortalFetchAsync(new DateTime(year, 1, 1), new DateTime(year, 12, 31), true, false);
        Assert.IsTrue(all.IncludesBackEntered);
        Assert.AreEqual("7", all.Tables.Single(t => t.Key == ReportTables.CasesOpenedByCategory).Total);
        Assert.AreEqual("3", all.Tables.Single(t => t.Key == ReportTables.ActivitiesByType).Total);

        var live = await portal.PortalFetchAsync(new DateTime(year, 1, 1), new DateTime(year, 12, 31), false, false);
        Assert.IsFalse(live.IncludesBackEntered);
        Assert.AreEqual("4", live.Tables.Single(t => t.Key == ReportTables.CasesOpenedByCategory).Total, "HIST-3: paper cases left out.");
        Assert.AreEqual("4", live.Tables.Single(t => t.Key == ReportTables.CasesOpenedByAge).Rows.Single(r => r.Label == "Not recorded").Value);
        Assert.AreEqual("0", live.Tables.Single(t => t.Key == ReportTables.ActivitiesByType).Total, "And what belongs to them.");
        StringAssert.StartsWith(live.ToCsv(), "Table,Row,Column,Count\r\n\"Records entered from paper\",\"Left out\",,\r\n");

        var tags = host.GetDataPortal<TagReport>();
        Assert.AreEqual("7", (await tags.PortalFetchAsync(new DateTime(year, 1, 1), new DateTime(year, 12, 31), TagReportModes.AnyTime, true, false))
            .Single(t => t.Path == "Paper report " + stem).Value);
        Assert.AreEqual("4", (await tags.PortalFetchAsync(new DateTime(year, 1, 1), new DateTime(year, 12, 31), TagReportModes.AnyTime, false, false))
            .Single(t => t.Path == "Paper report " + stem).Value);

        await using var conn = await TestDatabase.OpenAsync(TestDatabase.AppConnectionString);
        Assert.IsTrue(await conn.ExecuteScalarAsync<bool>(
            "SELECT EXISTS (SELECT 1 FROM audit.access_log WHERE user_id = @director AND detail = 'statistics report 1953-01-01 to 1953-12-31, without paper records')",
            new { director }));

        // Only a paper record's past is left out: what happens on it from the day it was entered is live work.
        var paperCase = await conn.ExecuteScalarAsync<Guid>(
            "SELECT id FROM mcm.case_file WHERE back_entered AND extract(year FROM opened_at) = @year LIMIT 1", new { year });
        Assert.IsTrue(await conn.ExecuteScalarAsync<bool>("SELECT mcm.from_paper(@paperCase, NULL, make_date(@year, 4, 2))", new { paperCase, year }));
        Assert.IsFalse(await conn.ExecuteScalarAsync<bool>(
            "SELECT mcm.from_paper(@paperCase, NULL, (now() AT TIME ZONE 'America/Chicago')::date)", new { paperCase }));
        var liveCase = await conn.ExecuteScalarAsync<Guid>(
            "SELECT id FROM mcm.case_file WHERE NOT back_entered AND extract(year FROM opened_at) = @year LIMIT 1", new { year });
        Assert.IsFalse(await conn.ExecuteScalarAsync<bool>("SELECT mcm.from_paper(@liveCase, NULL, make_date(@year, 4, 2))", new { liveCase, year }));
    }

    [TestMethod]
    public async Task ATagCountsEachCaseOnceWithTheTagsBelowIt()
    {
        var year = 1952;
        var stem = Guid.NewGuid().ToString("N")[..8];
        await using (var s = await TestDatabase.SessionsFor(null).BeginAsync())
        {
            var parent = await s.Connection.ExecuteScalarAsync<Guid>(s.Command(
                "INSERT INTO mcm.tag (name) VALUES (@n) RETURNING id", new { n = "Report parent " + stem }));
            var c1 = await s.Connection.ExecuteScalarAsync<Guid>(s.Command(
                "INSERT INTO mcm.tag (parent_id, name) VALUES (@parent, 'First') RETURNING id", new { parent }));
            var c2 = await s.Connection.ExecuteScalarAsync<Guid>(s.Command(
                "INSERT INTO mcm.tag (parent_id, name) VALUES (@parent, 'Second') RETURNING id", new { parent }));
            var tagsByCase = new[] { new[] { c1, c2 }, [c1], [parent], [c2], [parent] };
            foreach (var tags in tagsByCase)
            {
                var caseId = await TestData.CreateCaseAsync();
                await s.Connection.ExecuteAsync(s.Command(
                    "UPDATE mcm.case_file SET opened_at = make_timestamptz(@year, 5, 1, 12, 0, 0, 'America/Chicago') WHERE id = @caseId",
                    new { caseId, year }));
                foreach (var tag in tags)
                    await s.Connection.ExecuteAsync(s.Command(
                        "INSERT INTO mcm.case_tag (case_id, tag_id, added_at) VALUES (@caseId, @tag, make_timestamptz(@year, 5, 2, 12, 0, 0, 'America/Chicago'))",
                        new { caseId, tag, year }));
            }
            await s.CommitAsync();
        }
        var director = await TestData.CreateUserAsync("director");
        await using var host = HostFor(await SignInAsync(director));
        // Open in 1952 (and still open, so in any later period too): every tag applied during the case.
        var report = await host.GetDataPortal<TagReport>().PortalFetchAsync(new DateTime(year, 1, 1), new DateTime(year, 12, 31), TagReportModes.AnyTime, true, false);
        Assert.AreEqual("5", report.Single(t => t.Path == "Report parent " + stem).Value, "Each case once, however many tags below.");
        Assert.AreEqual("<3", report.Single(t => t.Path == $"Report parent {stem} › First").Value);
        Assert.AreEqual(2, report.Single(t => t.Path == $"Report parent {stem} › Second").Depth);
        // None closed: nothing at closure.
        var atClosure = await host.GetDataPortal<TagReport>().PortalFetchAsync(new DateTime(year, 1, 1), new DateTime(year, 12, 31), TagReportModes.AtClosure, true, false);
        Assert.AreEqual("0", atClosure.Single(t => t.Path == "Report parent " + stem).Value);
    }
}

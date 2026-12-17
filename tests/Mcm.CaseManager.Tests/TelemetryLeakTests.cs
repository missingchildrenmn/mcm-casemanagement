using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using Dapper;
using Mcm.CaseManager.Dal;
using Mcm.CaseManager.Dal.Postgres;
using Mcm.CaseManager.Telemetry;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Logs;
using OpenTelemetry.Trace;

namespace Mcm.CaseManager.Tests;

/// <summary>
/// SEC-8 for telemetry: synthetic client names go through every path that could carry them into
/// a span or a log record (a query string, a search, a database parameter, a database error that
/// quotes the value, a logged exception, an access-log detail, a path no route matched), and none
/// may reach what the exporters see.
/// </summary>
[TestClass]
public sealed class TelemetryLeakTests
{
    // Synthetic names, unusual enough not to turn up by accident.
    private const string GivenName = "Quillonia";
    private const string FamilyName = "Brackenvane";
    private static readonly string[] Names = [GivenName, FamilyName];

    [TestMethod]
    public async Task NoClientNamesReachSpansOrLogs()
    {
        var spans = new ConcurrentQueue<string>();
        var logs = new ConcurrentQueue<string>();
        var spanCount = 0;
        var personId = await TestData.CreatePersonAsync(GivenName, FamilyName);
        var intake = await TestData.CreateUserAsync("intake");

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Logging.SetMinimumLevel(LogLevel.Debug);
        builder.Services.AddMcmOpenTelemetry(
            tracing => tracing.AddProcessor(new Capture<Activity>(a => { Interlocked.Increment(ref spanCount); spans.Enqueue(Describe(a)); })),
            _ => { },
            logging => logging.AddProcessor(new Capture<LogRecord>(r => logs.Enqueue(Describe(r)))));
        builder.Services.AddHealthChecks().AddAsyncCheck("database", async () =>
        {
            await using var command = TestDatabase.AppDataSource.CreateCommand("SELECT 'probe-check'");
            await command.ExecuteScalarAsync();
            return Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckResult.Healthy();
        });
        await using var app = builder.Build();
        app.UseMcmTelemetry();
        app.MapHealthChecks("/readyz");
        app.Services.StartMcmTelemetry();
        // As in Program.cs: a 404 is re-executed as /not-found, whose route the span then carries.
        app.UseStatusCodePagesWithReExecute("/not-found");
        app.MapGet("/not-found", () => Results.Text("not found"));

        app.MapGet("/people/{id:guid}", async (Guid id, string? q, ILogger<TelemetryLeakTests> logger) =>
        {
            // A search with the name as a database parameter, as the people search does.
            var found = await new PersonDal(TestDatabase.SessionsFor(intake)).SearchAsync(q ?? string.Empty, 10);
            logger.LogInformation("Search on {PersonId} found {Count}", id, found.Count);

            // A database error that quotes the value ("invalid input syntax for type integer: ..."), logged with its exception.
            try
            {
                await using var connection = await TestDatabase.AppDataSource.OpenConnectionAsync();
                await connection.ExecuteScalarAsync<int>("SELECT @value::integer", new { value = q });
            }
            catch (Npgsql.PostgresException ex)
            {
                logger.LogWarning(ex, "A query failed on {PersonId}", id);
                // As Blazor's renderer does: the exception's message in the template.
                logger.LogWarning(ex, "Unhandled exception rendering component: {Message}", ex.Message);
            }
            // As ASP.NET Core's hosting log does at Information (off by default in appsettings).
            logger.LogInformation("Request starting {Protocol} GET {Url}", "HTTP/1.1", $"http://localhost/people/{id}?q={Uri.EscapeDataString(q ?? string.Empty)}"); // encoded, as hosting logs it

            // An access-log entry whose detail holds the search text.
            await TestDatabase.DalFor(intake).Audit.WriteAccessAsync(new AccessLogEntry(AccessAction.Search, "person", [id], Detail: q));
            await TestDatabase.DalFor(intake).Audit.WriteAccessAsync(new AccessLogEntry(AccessAction.AccessDenied, "person", [id], Detail: q));
            return Results.Ok();
        });
        await app.StartAsync();

        using (var client = app.GetTestClient())
        {
            var query = Uri.EscapeDataString(GivenName + " " + FamilyName);
            using var found = await client.GetAsync(new Uri($"/people/{personId}?q={query}&name={FamilyName}", UriKind.Relative));
            Assert.AreEqual(System.Net.HttpStatusCode.OK, found.StatusCode);
            using var notFound = await client.GetAsync(new Uri($"/people/{GivenName}-{FamilyName}?q={query}", UriKind.Relative));
            Assert.AreEqual(System.Net.HttpStatusCode.NotFound, notFound.StatusCode);
            using var probe = await client.GetAsync(new Uri($"/readyz?name={FamilyName}", UriKind.Relative));
        }

        // The nightly match check reads every person, the new one too.
        var check = new NightlyMatchCheck(TestDatabase.AppDataSource, TimeProvider.System,
            app.Services.GetRequiredService<ILogger<NightlyMatchCheck>>());
        Assert.IsNotNull(await check.RunOnceAsync(CancellationToken.None));

        await app.StopAsync();
        app.Services.GetRequiredService<TracerProvider>().ForceFlush();

        // The test saw what it meant to: the request, the database and the exception.
        Assert.IsGreaterThan(5, spanCount);
        Assert.IsTrue(spans.Any(s => s.Contains("db.query.text", StringComparison.Ordinal)), "No database spans were captured.");
        Assert.IsTrue(spans.Any(s => s.Contains("nightly match check", StringComparison.Ordinal)), "No match-check span.");
        Assert.IsTrue(spans.Any(s => s.Contains(AccessAction.AccessDenied, StringComparison.Ordinal)), "No refusal event on the request span.");
        Assert.IsTrue(logs.Any(l => l.Contains("PostgresException", StringComparison.Ordinal)), "The logged exception wasn't captured.");
        Assert.IsTrue(spans.Any(s => s.Contains("http.route=/not-found", StringComparison.Ordinal)), "The 404 wasn't re-executed.");
        Assert.IsFalse(spans.Any(s => s.Contains("readyz", StringComparison.Ordinal) || s.Contains("probe-check", StringComparison.Ordinal)),
            "A health probe's work was traced.");

        var leaks = spans.Concat(logs).Where(text => Names.Any(n => text.Contains(n, StringComparison.OrdinalIgnoreCase))).ToList();
        Assert.IsEmpty(leaks, "Client names reached telemetry (SEC-8):\n" + string.Join("\n---\n", leaks));
    }

    /// <summary>The console's JSON lines follow the same rule: an exception's message never shows.</summary>
    [TestMethod]
    public void ConsoleLinesCarryNoExceptionMessages()
    {
        var formatter = new McmJsonConsoleFormatter();
        var error = new InvalidOperationException($"invalid input syntax for type integer: \"{GivenName}\"");
        var withException = new List<KeyValuePair<string, object?>>
        {
            new("Message", error.Message),
            new("PersonId", Guid.Empty),
            new(TelemetryScrubbing.OriginalFormat, "Unhandled exception on {PersonId}: {Message}"),
        };
        using var output = new StringWriter();
        formatter.Write(new Microsoft.Extensions.Logging.Abstractions.LogEntry<List<KeyValuePair<string, object?>>>(
            LogLevel.Warning, "Test", default, withException, error, (_, _) => $"Unhandled exception: {GivenName}"), null, output);
        formatter.Write(new Microsoft.Extensions.Logging.Abstractions.LogEntry<List<KeyValuePair<string, object?>>>(
            LogLevel.Information, "Test", default, [new(TelemetryScrubbing.OriginalFormat, "Search on {PersonId}"), new("PersonId", Guid.Empty)],
            null, (_, _) => $"Search on {Guid.Empty}"), null, output);

        var lines = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.HasCount(2, lines);
        foreach (var line in lines)
            using (System.Text.Json.JsonDocument.Parse(line)) { }
        Assert.IsFalse(Names.Any(n => output.ToString().Contains(n, StringComparison.Ordinal)), output.ToString());
        StringAssert.Contains(lines[0], "System.InvalidOperationException");
        StringAssert.Contains(lines[0], Guid.Empty.ToString());
        StringAssert.Contains(lines[1], $"Search on {Guid.Empty}");
    }

    [TestMethod]
    public void UrlsLoseTheirQueryStrings()
    {
        Assert.AreEqual("https://login.example.org/tenant/token",
            TelemetryScrubbing.WithoutQuery($"https://user:pw@login.example.org/tenant/token?name={FamilyName}#{GivenName}"));
        Assert.AreEqual("/people", TelemetryScrubbing.WithoutQuery($"/people?q={FamilyName}"));
        Assert.AreEqual("GET https://host/people/1 and /people done",
            TelemetryScrubbing.WithoutQueryStrings($"GET https://host/people/1?q={FamilyName}%20{GivenName} and /people?q={GivenName}#x done"));

        TelemetryScrubbing.ScrubRecordedExceptions();
        using var source = new ActivitySource("Mcm.CaseManager.Tests.Scrubbing");
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s == source,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(listener);
        using var activity = source.StartActivity("client call", ActivityKind.Client)!;
        activity.SetTag("url.full", $"https://api.example.org/find?who={FamilyName}");
        activity.SetTag("url.query", $"who={FamilyName}");
        activity.SetStatus(ActivityStatusCode.Error, $"Not found: {FamilyName}");
        try
        {
            throw new InvalidOperationException($"No {GivenName}", new FormatException(FamilyName));
        }
        catch (InvalidOperationException ex)
        {
            activity.AddException(ex);
        }
        new TelemetryScrubbing.SpanScrubber().OnEnd(activity);

        var text = Describe(activity);
        Assert.IsFalse(Names.Any(n => text.Contains(n, StringComparison.Ordinal)), text);
        StringAssert.Contains(text, "exception.type=System.InvalidOperationException");
        StringAssert.Contains(text, "---> System.FormatException");
        StringAssert.Contains(text, nameof(UrlsLoseTheirQueryStrings));
    }

    private static string Describe(Activity a)
    {
        var text = new StringBuilder();
        text.AppendLine($"span {a.DisplayName} {a.OperationName} {a.Status} {a.StatusDescription}");
        foreach (var tag in a.TagObjects)
            text.AppendLine($"  {tag.Key}={tag.Value}");
        foreach (var e in a.Events)
        {
            text.AppendLine($"  event {e.Name}");
            foreach (var tag in e.Tags)
                text.AppendLine($"    {tag.Key}={tag.Value}");
        }
        foreach (var item in a.Baggage)
            text.AppendLine($"  baggage {item.Key}={item.Value}");
        return text.ToString();
    }

    private static string Describe(LogRecord r)
    {
        var text = new StringBuilder();
        text.AppendLine($"log {r.CategoryName} {r.LogLevel} {r.FormattedMessage} {r.Body} {r.Exception}");
        foreach (var attribute in r.Attributes ?? [])
            text.AppendLine($"  {attribute.Key}={attribute.Value}");
        return text.ToString();
    }

    /// <summary>Sees each span or log record as an exporter would: after the scrubbing processors.</summary>
    private sealed class Capture<T>(Action<T> onEnd) : BaseProcessor<T>
    {
        public override void OnEnd(T data) => onEnd(data);
    }
}

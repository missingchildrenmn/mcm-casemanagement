using System.Diagnostics;
using System.Text;
using OpenTelemetry;
using OpenTelemetry.Logs;

namespace Mcm.CaseManager.Telemetry;

/// <summary>
/// SEC-8 for telemetry: what could carry client data is removed before any exporter sees a span
/// or a log record. Query strings (search text, names typed into a box), exception messages
/// (a database error can quote a value: see <see cref="ScrubRecordedExceptions"/>) and paths no
/// route matched (whatever someone typed).
/// Stack frames and exception types stay: they are code, not data.
/// TelemetryLeakTests proves it with synthetic names.
/// </summary>
public static partial class TelemetryScrubbing
{
    /// <summary>Span tags dropped outright.</summary>
    private static readonly string[] DroppedTags = ["url.query", "http.target"];

    /// <summary>Span tags holding a whole URL: kept without the query, fragment or user name.</summary>
    private static readonly string[] UrlTags = ["url.full", "http.url"];

    public sealed class SpanScrubber : BaseProcessor<Activity>
    {
        public override void OnEnd(Activity data)
        {
            ArgumentNullException.ThrowIfNull(data);
            foreach (var tag in DroppedTags)
                if (data.GetTagItem(tag) is not null)
                    data.SetTag(tag, null);
            foreach (var tag in UrlTags)
                if (data.GetTagItem(tag) is string url)
                    data.SetTag(tag, WithoutQuery(url));
            // A server span's path becomes its route template ("/people/{Id:guid}"): a path no route
            // matched is whatever was typed in the address bar, and a 404 re-executed as /not-found
            // keeps the typed path while its route says "/not-found".
            if (data.Kind == ActivityKind.Server && data.GetTagItem("url.path") is not null)
                data.SetTag("url.path", data.GetTagItem("http.route") as string);
            // A status description is usually the exception's message.
            if (data.Status == ActivityStatusCode.Error && !string.IsNullOrEmpty(data.StatusDescription))
                data.SetStatus(ActivityStatusCode.Error, data.GetTagItem("error.type") as string);
        }
    }

    private static readonly Lazy<ActivityListener> ExceptionListener = new(() =>
    {
        var listener = new ActivityListener
        {
            ShouldListenTo = _ => true,
            // Takes no part in sampling: OpenTelemetry's own listener decides what is recorded.
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.None,
            SampleUsingParentId = (ref ActivityCreationOptions<string> _) => ActivitySamplingResult.None,
            ExceptionRecorder = RecordException,
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    });

    /// <summary>
    /// Makes <see cref="Activity.AddException"/> (Npgsql records a failed command with it) write
    /// the exception's type and stack frames only. An event can't be changed once added, so this
    /// supplies the message and stack trace tags before the default ones (message, ToString())
    /// would be.
    /// </summary>
    public static void ScrubRecordedExceptions() => _ = ExceptionListener.Value;

    private static void RecordException(Activity activity, Exception exception, ref TagList tags)
    {
        tags.Add("exception.message", string.Empty);
        tags.Add("exception.stacktrace", Frames(exception));
    }

    /// <summary>
    /// A log record with an exception goes as its message template (not filled in), the values
    /// that aren't text (ids, counts), and the exception's type and stack frames. Text values go:
    /// framework messages put the exception's message in one ("Unhandled exception rendering
    /// component: {Message}").
    /// </summary>
    public sealed class LogScrubber : BaseProcessor<LogRecord>
    {
        public override void OnEnd(LogRecord data)
        {
            ArgumentNullException.ThrowIfNull(data);
            if (data.Exception is not { } ex)
            {
                // No exception: the message and values keep their text, without query strings
                // (a request URL logged at Information carries the search text).
                if (data.FormattedMessage is { } message)
                    data.FormattedMessage = WithoutQueryStrings(message);
                if (data.Attributes is { } values0)
                    data.Attributes = WithoutQueryStrings(values0);
                return;
            }
            var (template, values) = ScrubValues(data.Attributes);
            var attributes = new List<KeyValuePair<string, object?>>(values)
            {
                new("exception.type", ex.GetType().FullName),
                new("exception.stacktrace", Frames(ex)),
            };
            data.Attributes = attributes;
            data.FormattedMessage = template;
            data.Body = template;
            data.Exception = null;
        }
    }

    /// <summary>A web address or path with a query string or fragment, in log text.</summary>
    [System.Text.RegularExpressions.GeneratedRegex("""(?<url>(?:https?://|/)[^\s?#"'<>]*)[?#][^\s"'<>]*""")]
    private static partial System.Text.RegularExpressions.Regex UrlWithQuery();

    /// <summary>Log text with every web address's or path's query string and fragment removed.</summary>
    public static string WithoutQueryStrings(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return UrlWithQuery().Replace(text, "${url}");
    }

    /// <summary>
    /// A record's values with query strings removed from text, and values that are a query string
    /// (ASP.NET Core's "QueryString") dropped.
    /// </summary>
    public static List<KeyValuePair<string, object?>> WithoutQueryStrings(IEnumerable<KeyValuePair<string, object?>> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        var kept = new List<KeyValuePair<string, object?>>();
        foreach (var value in values)
        {
            if (value.Key.Equals("QueryString", StringComparison.OrdinalIgnoreCase))
                continue;
            kept.Add(value.Key != OriginalFormat && value.Value is string text ? new(value.Key, WithoutQueryStrings(text)) : value);
        }
        return kept;
    }

    /// <summary>The name a log message template has among a record's values.</summary>
    public const string OriginalFormat = "{OriginalFormat}";

    /// <summary>
    /// A log record's template and the values worth keeping when it carries an exception: no
    /// text values, which may hold the exception's message (or anything else typed).
    /// </summary>
    public static (string? Template, List<KeyValuePair<string, object?>> Values) ScrubValues(
        IEnumerable<KeyValuePair<string, object?>>? values)
    {
        string? template = null;
        var kept = new List<KeyValuePair<string, object?>>();
        foreach (var value in values ?? [])
        {
            if (value.Key == OriginalFormat)
            {
                template = value.Value as string;
                kept.Add(value);
            }
            else if (value.Value is null or Guid or bool || (value.Value.GetType().IsPrimitive) || value.Value is decimal
                     or DateTime or DateTimeOffset or TimeSpan or Enum)
                kept.Add(value);
        }
        return (template, kept);
    }

    /// <summary>The URL without its query string, fragment or user info.</summary>
    public static string WithoutQuery(string url)
    {
        ArgumentNullException.ThrowIfNull(url);
        // Only web addresses: on Linux "/people?q=..." parses as an absolute file: URI.
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
            return uri.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped);
        var cut = url.IndexOfAny(['?', '#']);
        return cut < 0 ? url : url[..cut];
    }

    /// <summary>The exception's type, its inner exceptions' types, and their stack frames: never a message.</summary>
    public static string Frames(Exception ex)
    {
        var text = new StringBuilder();
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (e != ex)
                text.AppendLine("---> " + e.GetType().FullName);
            if (e.StackTrace is { } frames)
                text.AppendLine(frames);
        }
        return text.ToString();
    }
}

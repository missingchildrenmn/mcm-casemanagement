using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Console;

namespace Mcm.CaseManager.Telemetry;

/// <summary>
/// Console logs as one JSON object per line ("Logging:Console:FormatterName": "mcm-json"), with
/// the same SEC-8 rule as the OTLP logs (<see cref="TelemetryScrubbing.LogScrubber"/>): a record
/// with an exception keeps its template, its non-text values, and the exception's type and stack
/// frames, never its message; any other record loses the query strings in its text. The trace
/// and span ids tie a line to its request in a collector.
/// </summary>
public sealed class McmJsonConsoleFormatter() : ConsoleFormatter(FormatterName)
{
    public const string FormatterName = "mcm-json";

    public override void Write<TState>(in LogEntry<TState> logEntry, IExternalScopeProvider? scopeProvider, TextWriter textWriter)
    {
        ArgumentNullException.ThrowIfNull(textWriter);
        var buffer = new ArrayBufferWriter<byte>();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteString("Timestamp", DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture));
            json.WriteString("LogLevel", logEntry.LogLevel.ToString());
            json.WriteString("Category", logEntry.Category);
            json.WriteNumber("EventId", logEntry.EventId.Id);
            if (Activity.Current is { } activity)
            {
                json.WriteString("TraceId", activity.TraceId.ToHexString());
                json.WriteString("SpanId", activity.SpanId.ToHexString());
            }

            var values = logEntry.State as IEnumerable<KeyValuePair<string, object?>>;
            if (logEntry.Exception is { } ex)
            {
                var (template, kept) = TelemetryScrubbing.ScrubValues(values);
                json.WriteString("Message", template ?? string.Empty);
                WriteState(json, kept);
                json.WriteString("ExceptionType", ex.GetType().FullName);
                json.WriteString("StackTrace", TelemetryScrubbing.Frames(ex));
            }
            else
            {
                json.WriteString("Message", TelemetryScrubbing.WithoutQueryStrings(logEntry.Formatter(logEntry.State, null)));
                if (values is not null)
                    WriteState(json, TelemetryScrubbing.WithoutQueryStrings(values));
            }
            json.WriteEndObject();
        }
        textWriter.WriteLine(Encoding.UTF8.GetString(buffer.WrittenSpan));
    }

    private static void WriteState(Utf8JsonWriter json, IEnumerable<KeyValuePair<string, object?>> values)
    {
        json.WriteStartObject("State");
        foreach (var (key, value) in values)
            json.WriteString(key, Convert.ToString(value, CultureInfo.InvariantCulture));
        json.WriteEndObject();
    }
}

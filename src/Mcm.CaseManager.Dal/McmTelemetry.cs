using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Mcm.CaseManager.Dal;

/// <summary>
/// The app's own spans and metrics. They are exported only when an OTLP collector is configured
/// (the web app's Telemetry/McmTelemetrySetup.cs); otherwise nothing listens and they cost nothing.
/// SEC-8: tags carry fixed words (an action, a record type, an outcome) and counts, never names,
/// narratives, file contents, search text, record ids or addresses.
/// </summary>
public static class McmTelemetry
{
    /// <summary>The name of both the activity source and the meter.</summary>
    public const string Name = "Mcm.CaseManager";

    public static readonly ActivitySource Source = new(Name);

    public static readonly Meter Meter = new(Name);

    /// <summary>Access-log entries by action: sign-ins, refusals, views, exports (AUD-2).</summary>
    public static readonly Counter<long> AccessEvents = Meter.CreateCounter<long>(
        "mcm.access.events", "{event}", "Access-log entries written, by action and record type.");

    /// <summary>Reminder emails, by kind and outcome (TASK-3).</summary>
    public static readonly Counter<long> ReminderMails = Meter.CreateCounter<long>(
        "mcm.reminder_mail.messages", "{message}", "Reminder emails sent or failed, by outcome.");

    public static readonly Histogram<double> MatchCheckDuration = Meter.CreateHistogram<double>(
        "mcm.match_check.duration", "s", "How long the nightly match check took (LINK-2).");

    public static readonly Counter<long> MatchCheckRaised = Meter.CreateCounter<long>(
        "mcm.match_check.raised", "{connection}", "Possible connections the nightly match check raised.");

    public static readonly Histogram<double> ExportDuration = Meter.CreateHistogram<double>(
        "mcm.export.duration", "s", "How long a full export took (ADM-3), by outcome.");

    public static readonly Histogram<double> MigrationDuration = Meter.CreateHistogram<double>(
        "mcm.migration.duration", "s", "How long the database migrations took at startup.");

    /// <summary>Tag names used by the app's own spans and metrics.</summary>
    public static class Tags
    {
        public const string Action = "mcm.action";
        public const string RecordType = "mcm.record_type";
        public const string Outcome = "mcm.outcome";
        public const string Kind = "mcm.kind";
        public const string Count = "mcm.count";
    }

    /// <summary>Values of <see cref="Tags.Outcome"/>.</summary>
    public static class Outcomes
    {
        public const string Completed = "completed";
        public const string Failed = "failed";
        public const string Refused = "refused";
        public const string CutOff = "cut-off";
        public const string Sent = "sent";
        public const string NotRecorded = "sent-not-recorded";
        public const string BadAddress = "bad-address";
    }

    /// <summary>Marks a span as failed with the exception's type only: its message may hold client data (SEC-8).</summary>
    public static void SetFailed(Activity? activity, Exception ex)
    {
        ArgumentNullException.ThrowIfNull(ex);
        activity?.SetStatus(ActivityStatusCode.Error, ex.GetType().Name);
        activity?.SetTag("error.type", ex.GetType().FullName);
    }
}

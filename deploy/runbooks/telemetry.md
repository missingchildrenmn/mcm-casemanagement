# Runbook: logs and telemetry

For a volunteer who has never seen the system. Covers SEC-6 and SEC-8 as amended in
`docs/plan.md` section 4.

## What the app writes

- **Logs**: one JSON object per line on the container's console (time in UTC, level,
  category, message). They name records by id only, never a name, a narrative, search text or
  file contents (SEC-8), so a log line can be shared with a helper. Errors give the exception's
  type, not its message.
- **Traces and metrics** (OpenTelemetry), only when a collector is configured (below): how long
  pages and database queries take, sign-ins and refusals by kind, reminder emails sent or
  failed, how long the nightly match check, a full export and the startup migrations took.
  Query strings, database values and exception messages are removed before anything is sent.

The access log inside the database (who looked at what) is separate and is the record for
audits; these logs are for keeping the system running.

## Where the logs go

| Host | Where | Kept |
|---|---|---|
| Azure | The Log Analytics workspace (`$LOGS`, [Azure runbook](azure.md) step 4) | 30 days |
| Docker Compose | `docker compose logs app` on the host | Until the container is replaced |
| Kubernetes | `kubectl logs` on the app's deployment (and the cluster's log collector, if it has one) | Per the cluster |

### Read the logs on Azure

In the portal: the Log Analytics workspace, then **Logs**, and a query such as:

```kusto
ContainerAppConsoleLogs_CL
| where ContainerAppName_s == "mcm"
| where TimeGenerated > ago(1d)
| project TimeGenerated, Log_s
| order by TimeGenerated desc
```

Add `| where Log_s has "Warning" or Log_s has "Error"` for problems only. To follow what a user
reported, narrow to the minutes around the time they give, then use the record id from the
page's address to find the matching line in the access-log reports in the app.

To keep logs a different number of days (30 is the plan; Log Analytics allows 30 to 730), put
the number in place of `<days>`:

```sh
az monitor log-analytics workspace update -g $RG -n $LOGS --retention-time <days>
```

## Traces and metrics (optional)

Off unless `OTEL_EXPORTER_OTLP_ENDPOINT` is set on the app. **Only point it at a collector MCM
runs** (or, before go-live, one Rocky runs): never a vendor's hosted service. The rule is in
`docs/plan.md` section 4 and `CLAUDE.md`.

Settings (environment variables on the app):

| Setting | Example | Meaning |
|---|---|---|
| `OTEL_EXPORTER_OTLP_ENDPOINT` | `http://otel-collector:4317` | The collector. Turns export on. |
| `OTEL_EXPORTER_OTLP_PROTOCOL` | `grpc` (default) or `http/protobuf` | How to talk to it. |
| `OTEL_EXPORTER_OTLP_HEADERS` | `x-api-key=...` | A key the collector asks for; a secret, so set it as one. |

Where to set them:

- **Docker Compose**: `MCM_OTLP_ENDPOINT` in `.env` (`env.example` has the line), then
  `docker compose up -d`.
- **Kubernetes**: `app.extraEnv` in the Helm values, and let the app's network policy reach
  the collector.
- **Azure**: `az containerapp update -g $RG -n $APP --set-env-vars OTEL_EXPORTER_OTLP_ENDPOINT=...`
  (a header key goes in as a secret: `az containerapp secret set`, then `secretref:`).

The app writes "OpenTelemetry export is on." or "...is off" when it starts.

What a collector receives:

| Name | What |
|---|---|
| `mcm.access.events` | Access-log entries by action (`sign-in`, `sign-in-refused`, `access-denied`, `view`, `export`, ...) and record type |
| `mcm.reminder_mail.messages` | Reminder emails by kind and outcome (`sent`, `failed`, `sent-not-recorded`, `bad-address`: the user's notice address isn't valid) |
| `mcm.match_check.duration`, `mcm.match_check.raised` | The nightly match check's time and the possible connections it raised |
| `mcm.export.duration` | A full export's time, by outcome (`completed`, `refused`, `failed`, `cut-off`) |
| `mcm.migration.duration` | The database migrations at startup |
| ASP.NET Core, HttpClient, Npgsql and .NET runtime metrics | Request times, database pool use, memory and so on |
| Traces | Each request with its database commands (SQL text with placeholders, never values), the reminder check, the nightly match check, the export and the migrations |
| Logs | The same lines as the console |

For development, `dotnet run --project dev/Mcm.CaseManager.AppHost` (README "Local
development") runs a collector and dashboard locally.

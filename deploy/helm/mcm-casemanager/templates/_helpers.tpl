{{/* Names shared by the templates. */}}

{{- define "mcm.fullname" -}}
{{- .Release.Name | trunc 50 | trimSuffix "-" -}}
{{- end -}}

{{- define "mcm.dbCluster" -}}
{{- printf "%s-db" (include "mcm.fullname" .) -}}
{{- end -}}

{{- define "mcm.objectStore" -}}
{{- printf "%s-backups" (include "mcm.fullname" .) -}}
{{- end -}}

{{- define "mcm.backupServerName" -}}
{{- default (include "mcm.dbCluster" .) .Values.backup.serverName -}}
{{- end -}}

{{- define "mcm.labels" -}}
app.kubernetes.io/part-of: mcm-casemanager
app.kubernetes.io/instance: {{ .Release.Name }}
app.kubernetes.io/managed-by: {{ .Release.Service }}
helm.sh/chart: {{ printf "%s-%s" .Chart.Name .Chart.Version }}
{{- end -}}

{{- define "mcm.appSelector" -}}
app.kubernetes.io/name: mcm-casemanager
app.kubernetes.io/instance: {{ .Release.Name }}
{{- end -}}

{{- define "mcm.scanner" -}}
{{- printf "%s-clamav" (include "mcm.fullname" .) -}}
{{- end -}}

{{- define "mcm.scannerSelector" -}}
app.kubernetes.io/name: mcm-clamav
app.kubernetes.io/instance: {{ .Release.Name }}
{{- end -}}

{{/* Npgsql connection string: TLS to the cluster's read-write service, certificate checked. */}}
{{- define "mcm.connectionString" -}}
Host={{ include "mcm.dbCluster" .root }}-rw;Port=5432;Database=mcm;Username={{ .user }};Password=$({{ .passwordVar }});SSL Mode=VerifyFull;Root Certificate=/etc/mcm/db-ca/ca.crt
{{- end -}}

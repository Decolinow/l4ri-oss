{{- define "l4ri-app.name" -}}
{{- default .Chart.Name .Values.nameOverride | trunc 63 | trimSuffix "-" -}}
{{- end -}}

{{/*
  Name of the Secret the API reads instead of the chart-managed one (api.secrets.existingSecret), or empty. The value goes
  through tpl, so a wrapper chart can template it (for example "{{ .Release.Name }}-api-secrets"); a plain name is unchanged.
*/}}
{{- define "l4ri-app.api.existingSecret" -}}
{{- tpl (.Values.api.secrets.existingSecret | default "" | toString) . | trim -}}
{{- end -}}

{{- define "l4ri-app.api.fullname" -}}
{{- default (printf "%s-api" .Release.Name) .Values.api.fullnameOverride | trunc 63 | trimSuffix "-" -}}
{{- end -}}

{{- define "l4ri-app.web.fullname" -}}
{{- default (printf "%s-frontend" .Release.Name) .Values.web.fullnameOverride | trunc 63 | trimSuffix "-" -}}
{{- end -}}

{{- define "l4ri-app.labels" -}}
app.kubernetes.io/name: {{ include "l4ri-app.name" . }}
app.kubernetes.io/instance: {{ .Release.Name }}
app.kubernetes.io/managed-by: {{ .Release.Service }}
app.kubernetes.io/part-of: lari
helm.sh/chart: {{ .Chart.Name }}-{{ .Chart.Version | replace "+" "_" }}
{{- end -}}

{{/* "true" when this release runs next to other API replicas: api.config.deployment.mode=replicated, or auto (the default) with replicaCount above 1 or api.autoscaling.enabled. */}}
{{- define "l4ri-app.deployment.replicated" -}}
{{- $mode := .Values.api.config.deployment.mode | default "auto" | toString | lower -}}
{{- if or (eq $mode "replicated") (and (eq $mode "auto") (or (gt (int .Values.replicaCount) 1) .Values.api.autoscaling.enabled)) -}}true{{- end -}}
{{- end -}}

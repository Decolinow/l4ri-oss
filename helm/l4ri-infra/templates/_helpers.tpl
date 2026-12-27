{{- define "l4ri-infra.objectStorageName" -}}
{{- default (printf "%s-object-storage" .Release.Name) .Values.objectStorage.fullnameOverride -}}
{{- end -}}

{{- define "l4ri-infra.objectStorageLabels" -}}
app.kubernetes.io/name: object-storage
app.kubernetes.io/instance: {{ .Release.Name }}
app.kubernetes.io/managed-by: {{ .Release.Service }}
helm.sh/chart: {{ .Chart.Name }}-{{ .Chart.Version | replace "+" "_" }}
{{- end -}}

{{/*
Labels of the object-storage volumeClaimTemplate. Kubernetes refuses any change to that field, so an installed StatefulSet
keeps exactly the labels it already has (older releases wrote helm.sh/chart with their version) and a new one gets none
that depends on a version. Empty output means no labels.
*/}}
{{- define "l4ri-infra.objectStorageClaimLabels" -}}
{{- $labels := dict -}}
{{- $existing := lookup "apps/v1" "StatefulSet" .Release.Namespace (include "l4ri-infra.objectStorageName" .) -}}
{{- $claims := list -}}
{{- if $existing -}}{{- $claims = $existing.spec.volumeClaimTemplates | default list -}}{{- end -}}
{{- if $claims -}}
{{- range $claim := $claims -}}
{{- if eq $claim.metadata.name "data" -}}{{- $labels = $claim.metadata.labels | default dict -}}{{- end -}}
{{- end -}}
{{- else -}}
{{- $labels = dict "app.kubernetes.io/name" "object-storage" "app.kubernetes.io/instance" .Release.Name "app.kubernetes.io/managed-by" .Release.Service -}}
{{- with .Values.objectStorage.persistence.claimTemplateChartLabel -}}{{- $_ := set $labels "helm.sh/chart" . -}}{{- end -}}
{{- end -}}
{{- if $labels -}}{{- toYaml $labels -}}{{- end -}}
{{- end -}}

{{/* Requests and limits of the one-shot Job containers (bucket bootstrap, topic bootstrap): tiny curl/mcli clients and the Kafka CLI (a JVM). */}}
{{- define "l4ri-infra.jobResources" -}}
requests:
  cpu: 10m
  memory: 32Mi
limits:
  cpu: 200m
  memory: 128Mi
{{- end -}}

{{- define "l4ri-infra.kafkaJobResources" -}}
requests:
  cpu: 50m
  memory: 192Mi
limits:
  cpu: 500m
  memory: 512Mi
{{- end -}}

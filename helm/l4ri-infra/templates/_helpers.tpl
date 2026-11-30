{{- define "l4ri-infra.objectStorageName" -}}
{{- default (printf "%s-object-storage" .Release.Name) .Values.objectStorage.fullnameOverride -}}
{{- end -}}

{{- define "l4ri-infra.objectStorageLabels" -}}
app.kubernetes.io/name: object-storage
app.kubernetes.io/instance: {{ .Release.Name }}
app.kubernetes.io/managed-by: {{ .Release.Service }}
helm.sh/chart: {{ .Chart.Name }}-{{ .Chart.Version | replace "+" "_" }}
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

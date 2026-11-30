{{/* Names and endpoints of the optional bundled observability stack (observability.stack.*) and the API wiring to it. */}}
{{- define "l4ri-app.obs.loki.fullname" -}}
{{- printf "%s-loki" .Release.Name | trunc 63 | trimSuffix "-" -}}
{{- end -}}

{{- define "l4ri-app.obs.prometheus.fullname" -}}
{{- printf "%s-prometheus" .Release.Name | trunc 63 | trimSuffix "-" -}}
{{- end -}}

{{- define "l4ri-app.obs.grafana.fullname" -}}
{{- printf "%s-grafana" .Release.Name | trunc 63 | trimSuffix "-" -}}
{{- end -}}

{{- define "l4ri-app.obs.tempo.fullname" -}}
{{- printf "%s-tempo" .Release.Name | trunc 63 | trimSuffix "-" -}}
{{- end -}}

{{- define "l4ri-app.obs.collector.fullname" -}}
{{- printf "%s-collector" .Release.Name | trunc 63 | trimSuffix "-" -}}
{{- end -}}

{{- define "l4ri-app.obs.metricsService" -}}
{{- printf "%s-metrics" (include "l4ri-app.api.fullname" .) | trunc 63 | trimSuffix "-" -}}
{{- end -}}

{{- define "l4ri-app.obs.grafana.authSecretName" -}}
{{- default (printf "%s-grafana-auth" .Release.Name) .Values.observability.stack.grafana.auth.existingSecret -}}
{{- end -}}

{{/* "true" when the component is part of the rendered bundled stack. */}}
{{- define "l4ri-app.obs.loki.enabled" -}}
{{- if and .Values.observability.stack.enabled .Values.observability.stack.loki.enabled -}}true{{- end -}}
{{- end -}}
{{- define "l4ri-app.obs.prometheus.enabled" -}}
{{- if and .Values.observability.stack.enabled .Values.observability.stack.prometheus.enabled -}}true{{- end -}}
{{- end -}}
{{- define "l4ri-app.obs.kubeStateMetrics.fullname" -}}
{{- printf "%s-kube-state-metrics" .Release.Name | trunc 63 | trimSuffix "-" -}}
{{- end -}}
{{/* "true" when the optional kube-state-metrics (observability.stack.kubeStateMetrics) is rendered; it needs the bundled Prometheus that scrapes it. */}}
{{- define "l4ri-app.obs.kubeStateMetrics.enabled" -}}
{{- if and (include "l4ri-app.obs.prometheus.enabled" .) .Values.observability.stack.kubeStateMetrics.enabled -}}true{{- end -}}
{{- end -}}
{{/* "true" when the bundled Prometheus scrapes the bundled Qdrant (/metrics on 6333, with the API key when Qdrant requires one). */}}
{{- define "l4ri-app.obs.qdrantScrape.enabled" -}}
{{- if and (include "l4ri-app.obs.prometheus.enabled" .) .Values.observability.stack.prometheus.qdrantScrape.enabled (include "l4ri-app.qdrant.internal" .) -}}true{{- end -}}
{{- end -}}
{{- define "l4ri-app.obs.mongoExporter.fullname" -}}
{{- printf "%s-mongodb-exporter" .Release.Name | trunc 63 | trimSuffix "-" -}}
{{- end -}}
{{/* "true" when the optional MongoDB exporter is rendered: switched on, with the bundled MongoDB and the bundled Prometheus (the validation refuses the rest). */}}
{{- define "l4ri-app.obs.mongoExporter.enabled" -}}
{{- if and .Values.observability.exporters.mongodb.enabled (include "l4ri-app.obs.prometheus.enabled" .) (include "l4ri-app.mongodb.internal" .) -}}true{{- end -}}
{{- end -}}
{{- define "l4ri-app.obs.grafana.enabled" -}}
{{- if and .Values.observability.stack.enabled .Values.observability.stack.grafana.enabled -}}true{{- end -}}
{{- end -}}
{{- define "l4ri-app.obs.tempo.enabled" -}}
{{- if and .Values.observability.stack.enabled .Values.observability.stack.tempo.enabled -}}true{{- end -}}
{{- end -}}

{{/* "true" when the optional tail-sampling collector is rendered: it needs the bundled stack and its Tempo (validated in api-contract-validation.yaml). */}}
{{- define "l4ri-app.obs.collector.enabled" -}}
{{- if and .Values.observability.stack.enabled .Values.observability.stack.tempo.enabled .Values.observability.stack.collector.enabled -}}true{{- end -}}
{{- end -}}

{{/* The Loki URL the API sink uses: api.config.observability.loki.url, else the bundled Loki. Empty when neither applies. */}}
{{- define "l4ri-app.obs.lokiUrl" -}}
{{- $url := .Values.api.config.observability.loki.url | default "" | trim -}}
{{- if $url -}}{{ $url }}
{{- else if include "l4ri-app.obs.loki.enabled" . -}}http://{{ include "l4ri-app.obs.loki.fullname" . }}:3100
{{- end -}}
{{- end -}}

{{/* The Prometheus the API probes for the System status screen (/-/ready): api.config.status.probes.prometheusUrl, else the bundled Prometheus. Empty when neither applies (no Prometheus row). */}}
{{- define "l4ri-app.obs.prometheusProbeUrl" -}}
{{- $url := .Values.api.config.status.probes.prometheusUrl | default "" | trim -}}
{{- if $url -}}{{ $url }}
{{- else if include "l4ri-app.obs.prometheus.enabled" . -}}http://{{ include "l4ri-app.obs.prometheus.fullname" . }}:9090
{{- end -}}
{{- end -}}

{{/* OTLP endpoint for traces: the explicit per-signal endpoint, else the tail-sampling collector (when enabled: the collector then wins over a shared endpoint for traces, which keep the per-signal setting; an explicit traces endpoint is refused by the validation), else the bundled Tempo (gRPC) unless a shared endpoint is set. Never the shared endpoint itself (that is read by the host). */}}
{{- define "l4ri-app.obs.tracesEndpoint" -}}
{{- $o := .Values.api.config.observability.otlp -}}
{{- if ($o.tracesEndpoint | default "" | trim) -}}{{ $o.tracesEndpoint | trim }}
{{- else if include "l4ri-app.obs.collector.enabled" . -}}http://{{ include "l4ri-app.obs.collector.fullname" . }}:4317
{{- else if and (include "l4ri-app.obs.tempo.enabled" .) (not ($o.endpoint | default "" | trim)) (not ($o.endpointSecretRef.name | default "")) -}}http://{{ include "l4ri-app.obs.tempo.fullname" . }}:4317
{{- end -}}
{{- end -}}

{{/* Scrape port the API listens on for the metrics endpoint: the explicit value, else 9464 when the bundled Prometheus or a ServiceMonitor needs one. */}}
{{- define "l4ri-app.obs.scrapePort" -}}
{{- $o := .Values.api.config.observability -}}
{{- if and $o.enabled $o.scrape.enabled -}}
{{- if (toString $o.scrape.port | trim) -}}{{ toString $o.scrape.port | trim }}
{{- else if or (include "l4ri-app.obs.prometheus.enabled" .) .Values.observability.serviceMonitor.enabled -}}9464
{{- end -}}
{{- end -}}
{{- end -}}

{{/* Selector labels of the API pods and of one bundled component. */}}
{{- define "l4ri-app.obs.selector" -}}
app.kubernetes.io/name: {{ include "l4ri-app.name" .root }}
app.kubernetes.io/instance: {{ .root.Release.Name }}
app.kubernetes.io/component: {{ .component }}
{{- end -}}

{{/* Fixed pod security context of the bundled backends: non-root user, seccomp default, group-writable volumes. */}}
{{- define "l4ri-app.obs.podSecurityContext" -}}
runAsNonRoot: true
runAsUser: {{ .uid }}
runAsGroup: {{ .uid }}
fsGroup: {{ .uid }}
fsGroupChangePolicy: OnRootMismatch
seccompProfile:
  type: RuntimeDefault
{{- end -}}

{{- define "l4ri-app.obs.containerSecurityContext" -}}
allowPrivilegeEscalation: false
readOnlyRootFilesystem: true
capabilities:
  drop:
    - ALL
{{- end -}}

{{/* Alert groups on the Redis memory and the event bus (obs-alert-rules.yaml). */}}
{{- define "l4ri-app.obs.redisAlertGroups" -}}
- name: lari-redis
  rules:
    - alert: LariRedisMemoryHigh
      expr: lari_redis_memory_used_ratio > 0.80
      for: 5m
      labels:
        severity: warning
      annotations:
        summary: Redis memory use is above 80 percent of its limit
        description: The Redis that holds the locks and the run event bus is filling up. Check lari_redis_feed_lag (a slow observer keeps feed entries) and the run streams, or raise redis.eventBus.maxmemory.
    - alert: LariRedisMemoryCritical
      expr: lari_redis_memory_used_ratio > 0.95
      for: 1m
      labels:
        severity: critical
      annotations:
        summary: Redis memory use is above 95 percent of its limit
        description: With noeviction a full Redis refuses writes, and locks fail closed. Raise the memory or reduce the bus streams now.
    - alert: LariRedisBusShedding
      expr: increase(lari_redis_bus_shed_total[5m]) > 0
      labels:
        severity: warning
      annotations:
        summary: The run event bus is dropping delta events from the live tail
        description: Redis memory is above the high watermark. Live subscribers see the final message instead of token by token; the durable history is not affected.
    - alert: LariRedisUnreachable
      expr: lari_redis_up == 0
      for: 1m
      labels:
        severity: critical
      annotations:
        summary: The API cannot reach Redis
        description: Locks fail closed, the run event bus is unavailable and failed-login counters fall back to the durable store.
    - alert: LariRedisFeedLagHigh
      expr: lari_redis_feed_lag > 5000
      for: 2m
      labels:
        severity: warning
      annotations:
        summary: The durable run history is falling behind the event bus
        description: Entries wait in the global feed. Check that an observer holds every feed partition (Lari:Streaming:ObserverEnabled) and that the event store is healthy.
{{- end -}}

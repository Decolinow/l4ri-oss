{{/*
Renders one HTTP probe from a values map with path, initialDelaySeconds,
periodSeconds, timeoutSeconds and failureThreshold. An empty
initialDelaySeconds is omitted. The probe targets the container port named http.
*/}}
{{- define "l4ri-app.httpProbe" -}}
httpGet:
  path: {{ required "probe path is required." .path | quote }}
  port: http
{{- if not (kindIs "invalid" .initialDelaySeconds) }}
{{- if ne (toString .initialDelaySeconds) "" }}
initialDelaySeconds: {{ .initialDelaySeconds }}
{{- end }}
{{- end }}
periodSeconds: {{ .periodSeconds }}
timeoutSeconds: {{ .timeoutSeconds }}
failureThreshold: {{ .failureThreshold }}
{{- end -}}

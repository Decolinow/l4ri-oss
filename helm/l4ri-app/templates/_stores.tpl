{{/* Bundled Qdrant and Neo4j (RAG vector and graph stores): names and the endpoint the API uses. */}}
{{- define "l4ri-app.qdrant.fullname" -}}
{{- printf "%s-qdrant" .Release.Name | trunc 63 | trimSuffix "-" -}}
{{- end -}}

{{- define "l4ri-app.neo4j.fullname" -}}
{{- printf "%s-neo4j" .Release.Name | trunc 63 | trimSuffix "-" -}}
{{- end -}}

{{- define "l4ri-app.neo4j.authSecretName" -}}
{{- default (printf "%s-neo4j-auth" .Release.Name) .Values.neo4j.auth.existingSecret -}}
{{- end -}}

{{/* "true" when the chart deploys its own Qdrant: enabled, the API is deployed and nothing points elsewhere. */}}
{{- define "l4ri-app.qdrant.internal" -}}
{{- if and .Values.api.enabled .Values.qdrant.enabled (not (.Values.qdrant.external.host | default "" | trim)) (not (.Values.api.config.modules.qdrant.host | default "" | trim)) -}}true{{- end -}}
{{- end -}}

{{- define "l4ri-app.neo4j.internal" -}}
{{- if and .Values.api.enabled .Values.neo4j.enabled (not (.Values.neo4j.external.uri | default "" | trim)) (not (.Values.api.config.modules.neo4j.uri | default "" | trim)) -}}true{{- end -}}
{{- end -}}

{{/* Endpoint seen by the API: explicit api.config value first, then the external value, then the bundled service. */}}
{{- define "l4ri-app.qdrant.host" -}}
{{- if (.Values.api.config.modules.qdrant.host | default "" | trim) -}}{{ .Values.api.config.modules.qdrant.host | trim }}
{{- else if (.Values.qdrant.external.host | default "" | trim) -}}{{ .Values.qdrant.external.host | trim }}
{{- else if include "l4ri-app.qdrant.internal" . -}}{{ include "l4ri-app.qdrant.fullname" . }}
{{- end -}}
{{- end -}}

{{- define "l4ri-app.qdrant.port" -}}
{{- if (.Values.api.config.modules.qdrant.host | default "" | trim) -}}{{ .Values.api.config.modules.qdrant.port }}
{{- else if (.Values.qdrant.external.host | default "" | trim) -}}{{ .Values.qdrant.external.port }}
{{- else -}}6334{{- end -}}
{{- end -}}

{{- define "l4ri-app.qdrant.https" -}}
{{- if (.Values.api.config.modules.qdrant.host | default "" | trim) -}}{{ .Values.api.config.modules.qdrant.https }}
{{- else if (.Values.qdrant.external.host | default "" | trim) -}}{{ .Values.qdrant.external.https }}
{{- else -}}false{{- end -}}
{{- end -}}

{{- define "l4ri-app.neo4j.uri" -}}
{{- if (.Values.api.config.modules.neo4j.uri | default "" | trim) -}}{{ .Values.api.config.modules.neo4j.uri | trim }}
{{- else if (.Values.neo4j.external.uri | default "" | trim) -}}{{ .Values.neo4j.external.uri | trim }}
{{- else if include "l4ri-app.neo4j.internal" . -}}bolt://{{ include "l4ri-app.neo4j.fullname" . }}:7687
{{- end -}}
{{- end -}}

{{- define "l4ri-app.neo4j.user" -}}
{{- if and (not (.Values.api.config.modules.neo4j.uri | default "" | trim)) (.Values.neo4j.external.uri | default "" | trim) -}}{{ .Values.neo4j.external.user }}{{- else -}}{{ .Values.api.config.modules.neo4j.user }}{{- end -}}
{{- end -}}

{{- define "l4ri-app.qdrant.authSecretName" -}}
{{- default (printf "%s-qdrant-auth" .Release.Name) .Values.qdrant.auth.existingSecret -}}
{{- end -}}

{{/* "true" when the bundled Qdrant requires an API key (the default) and the API sends it. */}}
{{- define "l4ri-app.qdrant.authEnabled" -}}
{{- if and (include "l4ri-app.qdrant.internal" .) .Values.qdrant.auth.enabled -}}true{{- end -}}
{{- end -}}

{{/* Annotation line that keeps a generated Secret when the release is uninstalled (secrets.keepOnUninstall, default true). */}}
{{- define "l4ri-app.keepSecretAnnotation" -}}
{{- if .Values.secrets.keepOnUninstall -}}helm.sh/resource-policy: keep{{- end -}}
{{- end -}}

{{/* Bundled Redis (locks and cache, ephemeral): "true" when the API is deployed, redis.enabled, and nothing supplies a Redis connection. */}}
{{- define "l4ri-app.redis.fullname" -}}
{{- printf "%s-redis" .Release.Name | trunc 63 | trimSuffix "-" -}}
{{- end -}}

{{- define "l4ri-app.redis.authSecretName" -}}
{{- default (printf "%s-redis-auth" .Release.Name) .Values.redis.auth.existingSecret -}}
{{- end -}}

{{- define "l4ri-app.redis.internal" -}}
{{- if and .Values.api.enabled .Values.redis.enabled (not (.Values.api.secrets.redisConnectionString | default "" | trim)) (or (not (include "l4ri-app.api.existingSecret" .)) (.Values.redis.auth.existingSecret | default "" | trim)) -}}true{{- end -}}
{{- end -}}

{{/* The persistence provider the API is given: api.config.persistence.provider (mongodb by default), lower-cased. api-contract-validation.yaml rejects an unknown value and a provider without its connection string. */}}
{{- define "l4ri-app.persistence.provider" -}}
{{- .Values.api.config.persistence.provider | default "mongodb" | toString | lower -}}
{{- end -}}

{{/* Bundled MongoDB (primary persistence): names, the connection string from outside the chart, and when the chart deploys its own. */}}
{{- define "l4ri-app.mongodb.fullname" -}}
{{- printf "%s-mongodb" .Release.Name | trunc 63 | trimSuffix "-" -}}
{{- end -}}

{{- define "l4ri-app.mongodb.authSecretName" -}}
{{- default (printf "%s-mongodb-auth" .Release.Name) .Values.mongodb.auth.existingSecret -}}
{{- end -}}

{{/* Connection string the API gets from outside the chart: api.secrets.mongoConnectionString first, then mongodb.external.uri. */}}
{{- define "l4ri-app.mongodb.externalUri" -}}
{{- .Values.api.secrets.mongoConnectionString | default .Values.mongodb.external.uri | default "" | trim -}}
{{- end -}}

{{/*
  "true" when the chart deploys its own MongoDB: the API is deployed, the provider is mongodb, mongodb.enabled, and nothing
  supplies a connection string (api.secrets.mongoConnectionString, mongodb.external.uri). An api.secrets.existingSecret owns
  ConnectionStrings__Mongo and disables the bundled database, unless mongodb.auth.existingSecret is set too (GitOps: the
  password Secret is then yours and the API reads its connection-string key from it).
*/}}
{{- define "l4ri-app.mongodb.internal" -}}
{{- if and .Values.api.enabled .Values.mongodb.enabled (eq (include "l4ri-app.persistence.provider" .) "mongodb") (not (include "l4ri-app.mongodb.externalUri" .)) (or (not (include "l4ri-app.api.existingSecret" .)) (.Values.mongodb.auth.existingSecret | default "" | trim)) -}}true{{- end -}}
{{- end -}}

{{/* Percent-encoded user-info password (urlquery writes a space as +, which a MongoDB URI would read literally). */}}
{{- define "l4ri-app.mongodb.encode" -}}
{{- . | urlquery | replace "+" "%20" -}}
{{- end -}}

{{/* TLS of the bundled MongoDB: "true" when the chart deploys it and mongodb.tls.enabled. */}}
{{- define "l4ri-app.mongodb.tlsEnabled" -}}
{{- if and (include "l4ri-app.mongodb.internal" .) .Values.mongodb.tls.enabled -}}true{{- end -}}
{{- end -}}

{{- define "l4ri-app.mongodb.tlsSecretName" -}}
{{- default (printf "%s-mongodb-tls" .Release.Name) .Values.mongodb.tls.existingSecret -}}
{{- end -}}

{{/* Mount path of the CA certificate inside the API and init/backup containers (only ca.crt is projected there, never the private key). */}}
{{- define "l4ri-app.mongodb.caPath" -}}/etc/lari/mongo-tls/ca.crt{{- end -}}

{{/* Application database name. */}}
{{- define "l4ri-app.mongodb.database" -}}
{{- .Values.api.config.persistence.mongo.database | default "lari" | toString | trim -}}
{{- end -}}

{{/* Checksum of the TLS Secret as found in the cluster ("initial" before it exists, for example on first install or under helm template): pods restart when it is renewed. */}}
{{- define "l4ri-app.mongodb.tlsChecksum" -}}
{{- $secret := (lookup "v1" "Secret" .Release.Namespace (include "l4ri-app.mongodb.tlsSecretName" .)) | default dict -}}
{{- $data := (get $secret "data") | default dict -}}
{{- if $data -}}{{ toJson $data | sha256sum }}{{- else -}}initial{{- end -}}
{{- end -}}

{{/* Same for the credentials Secret: a rotated application password restarts the API pods (the init container re-applies it). */}}
{{- define "l4ri-app.mongodb.authChecksum" -}}
{{- $secret := (lookup "v1" "Secret" .Release.Namespace (include "l4ri-app.mongodb.authSecretName" .)) | default dict -}}
{{- $data := (get $secret "data") | default dict -}}
{{- if $data -}}{{ toJson $data | sha256sum }}{{- else -}}initial{{- end -}}
{{- end -}}

{{/* mongosh/mongodump TLS flags for containers that talk to the bundled MongoDB (empty with tls disabled). */}}
{{- define "l4ri-app.mongodb.clientTlsFlags" -}}
{{- if include "l4ri-app.mongodb.tlsEnabled" . -}}--tls --tlsCAFile {{ include "l4ri-app.mongodb.caPath" . }}{{- end -}}
{{- end -}}

{{/* Volume projecting only the CA certificate of the bundled MongoDB (name: mongo-ca). */}}
{{- define "l4ri-app.mongodb.caVolume" -}}
- name: mongo-ca
  secret:
    secretName: {{ include "l4ri-app.mongodb.tlsSecretName" . }}
    defaultMode: 0444
    items:
      - key: {{ .Values.mongodb.tls.caKey }}
        path: ca.crt
{{- end -}}

{{/* The same for mongodump and mongorestore, whose flags are --ssl and --sslCAFile. */}}
{{- define "l4ri-app.mongodb.dumpTlsFlags" -}}
{{- if include "l4ri-app.mongodb.tlsEnabled" . -}}--ssl --sslCAFile {{ include "l4ri-app.mongodb.caPath" . }}{{- end -}}
{{- end -}}

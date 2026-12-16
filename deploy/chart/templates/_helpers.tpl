{{- define "flagwise.labels" -}}
app.kubernetes.io/part-of: flagwise
app.kubernetes.io/instance: {{ .root.Release.Name }}
app.kubernetes.io/name: {{ .name }}
{{- end }}

{{- define "flagwise.commonLabels" -}}
helm.sh/chart: {{ .Chart.Name }}-{{ .Chart.Version }}
app.kubernetes.io/managed-by: {{ .Release.Service }}
{{- end }}

{{/* A digest pins the exact image; a tag is accepted for local builds. */}}
{{- define "flagwise.image" -}}
{{- if .image.digest -}}
{{ .root.Values.image.registry }}{{ .name }}@{{ .image.digest }}
{{- else -}}
{{ .root.Values.image.registry }}{{ .name }}:{{ required (printf "Set an image digest or tag for %s" .name) .image.tag }}
{{- end -}}
{{- end }}

{{- define "flagwise.containerSecurity" -}}
allowPrivilegeEscalation: false
readOnlyRootFilesystem: true
capabilities:
  drop: ["ALL"]
{{- end }}

{{/* Prefers spreading over zones and nodes, but keeps serving when a zone is gone. */}}
{{- define "flagwise.spread" -}}
{{- range $key := list "topology.kubernetes.io/zone" "kubernetes.io/hostname" }}
- maxSkew: 1
  topologyKey: {{ $key }}
  whenUnsatisfiable: ScheduleAnyway
  matchLabelKeys: ["pod-template-hash"]
  labelSelector:
    matchLabels:
      {{- include "flagwise.labels" $ | nindent 6 }}
{{- end }}
{{- end }}

{{/* Passwords reach connection strings through Kubernetes $(NAME) expansion, so they stay in Secrets. */}}
{{- define "flagwise.directConnection" -}}
Host={{ .root.Values.postgres.host }};Port={{ .root.Values.postgres.port }};Database={{ .name }};Username={{ .name }};Password=$(DB_PASSWORD)
{{- end }}

{{- define "flagwise.dbPassword" -}}
- name: DB_PASSWORD
  valueFrom:
    secretKeyRef: { name: {{ .root.Release.Name }}-{{ .name }}, key: db-password }
{{- end }}

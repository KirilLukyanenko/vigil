{{/* Service name; every object is named after it. */}}
{{- define "vigil.name" -}}
{{- $allowed := list "payments" "ledger" "risk" "cases" "agent" "simulator" -}}
{{- $name := required "name is required (payments, ledger, risk, cases, agent or simulator)" .Values.name -}}
{{- if not (has $name $allowed) -}}
{{- fail (printf "name %q is not a Vigil service; expected one of %s" $name (join ", " $allowed)) -}}
{{- end -}}
{{- $name -}}
{{- end -}}

{{/* Image reference: digest wins over tag; one of them is required. */}}
{{- define "vigil.image" -}}
{{- $repo := default (printf "kirillukyanenko/vigil-%s" (include "vigil.name" .)) .Values.image.repository -}}
{{- $base := printf "%s/%s" .Values.image.registry $repo -}}
{{- if .Values.image.digest -}}
{{- if not (hasPrefix "sha256:" .Values.image.digest) -}}
{{- fail "image.digest must look like sha256:<hex>" -}}
{{- end -}}
{{- printf "%s@%s" $base .Values.image.digest -}}
{{- else -}}
{{- printf "%s:%s" $base (required "set image.digest (preferred) or image.tag" .Values.image.tag) -}}
{{- end -}}
{{- end -}}

{{/* What runs, for labels and service.version: the tag, or the short digest. */}}
{{- define "vigil.version" -}}
{{- if .Values.image.digest -}}
{{- .Values.image.digest | trimPrefix "sha256:" | trunc 12 -}}
{{- else -}}
{{- .Values.image.tag | trunc 63 | trimSuffix "-" -}}
{{- end -}}
{{- end -}}

{{- define "vigil.selectorLabels" -}}
app.kubernetes.io/name: {{ include "vigil.name" . }}
app.kubernetes.io/instance: {{ .Release.Name }}
{{- end -}}

{{- define "vigil.labels" -}}
{{ include "vigil.selectorLabels" . }}
app.kubernetes.io/part-of: vigil
app.kubernetes.io/version: {{ include "vigil.version" . | quote }}
app.kubernetes.io/managed-by: {{ .Release.Service }}
helm.sh/chart: {{ printf "%s-%s" .Chart.Name .Chart.Version }}
{{- end -}}

{{/* Labels the data namespace's NetworkPolicies use to admit clients (deploy/platform/postgres, redis). */}}
{{- define "vigil.clientLabels" -}}
{{- if .Values.postgres.enabled }}
vigil.io/postgres-client: "true"
{{- end }}
{{- if .Values.redis.enabled }}
vigil.io/redis-client: "true"
{{- end }}
{{- end -}}

{{/* A NetworkPolicy peer in another namespace, selected by namespace name and pod labels. */}}
{{- define "vigil.peer" -}}
- namespaceSelector:
    matchLabels:
      kubernetes.io/metadata.name: {{ .namespace }}
  podSelector:
    matchLabels:
      {{- toYaml .podLabels | nindent 6 }}
{{- end -}}

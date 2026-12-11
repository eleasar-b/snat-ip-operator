{{/*
Chart name.
*/}}
{{- define "snat-ip-operator.name" -}}
{{- .Chart.Name | trunc 63 | trimSuffix "-" }}
{{- end }}

{{/*
Full name. Defaults to the release name if it already contains the chart name.
*/}}
{{- define "snat-ip-operator.fullname" -}}
{{- if contains .Chart.Name .Release.Name }}
{{- .Release.Name | trunc 63 | trimSuffix "-" }}
{{- else }}
{{- printf "%s-%s" .Release.Name .Chart.Name | trunc 63 | trimSuffix "-" }}
{{- end }}
{{- end }}

{{- define "snat-ip-operator.chart" -}}
{{- printf "%s-%s" .Chart.Name .Chart.Version | replace "+" "_" | trunc 63 | trimSuffix "-" }}
{{- end }}

{{- define "snat-ip-operator.selectorLabels" -}}
app.kubernetes.io/name: {{ include "snat-ip-operator.name" . }}
app.kubernetes.io/instance: {{ .Release.Name }}
{{- end }}

{{- define "snat-ip-operator.labels" -}}
helm.sh/chart: {{ include "snat-ip-operator.chart" . }}
{{ include "snat-ip-operator.selectorLabels" . }}
app.kubernetes.io/version: {{ .Chart.AppVersion | quote }}
app.kubernetes.io/managed-by: {{ .Release.Service }}
{{- end }}

{{- define "snat-ip-operator.serviceAccountName" -}}
{{- if .Values.serviceAccount.create }}
{{- default (include "snat-ip-operator.fullname" .) .Values.serviceAccount.name }}
{{- else }}
{{- required "serviceAccount.name is required when serviceAccount.create is false" .Values.serviceAccount.name }}
{{- end }}
{{- end }}

{{- define "snat-ip-operator.image" -}}
{{- printf "%s:%s" .Values.image.repository (default .Chart.AppVersion .Values.image.tag) }}
{{- end }}

{{- define "snat-ip-operator.unifiSecretDir" -}}
/var/run/secrets/unifi
{{- end }}

{{- define "snat-ip-operator.caCertificateDir" -}}
/var/run/secrets/unifi-ca
{{- end }}

{{/*
Prints "true" if a UniFi CA certificate source is configured.
*/}}
{{- define "snat-ip-operator.caCertificateEnabled" -}}
{{- $ca := .Values.unifi.caCertificate }}
{{- if and $ca.existingSecret $ca.existingConfigMap }}
{{- fail "unifi.caCertificate: set either existingSecret or existingConfigMap, not both" }}
{{- end }}
{{- if or $ca.existingSecret $ca.existingConfigMap }}true{{ end }}
{{- end }}

{{- define "snat-ip-operator.vyosSecretDir" -}}
/var/run/secrets/vyos
{{- end }}

{{- define "snat-ip-operator.vyosCaCertificateDir" -}}
/var/run/secrets/vyos-ca
{{- end }}

{{/*
Prints "true" if a VyOS CA certificate source is configured.
*/}}
{{- define "snat-ip-operator.vyosCaCertificateEnabled" -}}
{{- $ca := .Values.vyos.caCertificate }}
{{- if and $ca.existingSecret $ca.existingConfigMap }}
{{- fail "vyos.caCertificate: set either existingSecret or existingConfigMap, not both" }}
{{- end }}
{{- if or $ca.existingSecret $ca.existingConfigMap }}true{{ end }}
{{- end }}

{{/*
Prints "true" if at least one provider has the type VyOS.
*/}}
{{- define "snat-ip-operator.vyosEnabled" -}}
{{- range $name, $provider := .Values.operator.providers }}
{{- if and $provider (eq (lower (toString $provider.type)) "vyos") }}true{{ end }}
{{- end }}
{{- end }}

{{/*
Content of appsettings.json. The provider values are camelCase and are mapped to the
PascalCase properties of SnatOperator.Providers. UniFi and VyOS providers get apiKeyFile
and caCertificatePath from the unifi or vyos values unless they set them explicitly.
*/}}
{{- define "snat-ip-operator.appsettings" -}}
{{- $clusterName := required "operator.clusterName is required" .Values.operator.clusterName }}
{{- $caEnabled := include "snat-ip-operator.caCertificateEnabled" . }}
{{- $vyosCaEnabled := include "snat-ip-operator.vyosCaCertificateEnabled" . }}
{{- $vyosKeys := dict "baseUrl" "BaseUrl" "apiKeyFile" "ApiKeyFile" "caCertificatePath" "CaCertificatePath" "insecureSkipTlsVerify" "InsecureSkipTlsVerify" "timeout" "Timeout" "ruleNumberFrom" "RuleNumberFrom" "ruleNumberTo" "RuleNumberTo" "saveConfig" "SaveConfig" }}
{{- $unifiKeys := dict "baseUrl" "BaseUrl" "site" "Site" "apiKeyFile" "ApiKeyFile" "caCertificatePath" "CaCertificatePath" "insecureSkipTlsVerify" "InsecureSkipTlsVerify" "timeout" "Timeout" }}
{{- $providers := dict }}
{{- range $name, $provider := .Values.operator.providers }}
{{- if $provider }}
{{- $p := dict "Type" $provider.type }}
{{- if eq (lower (toString $provider.type)) "unifi" }}
{{- $values := default dict $provider.unifi }}
{{- $u := dict }}
{{- range $key, $property := $unifiKeys }}
{{- if hasKey $values $key }}
{{- $_ := set $u $property (get $values $key) }}
{{- end }}
{{- end }}
{{- if not $u.ApiKeyFile }}
{{- $_ := set $u "ApiKeyFile" (printf "%s/%s" (include "snat-ip-operator.unifiSecretDir" $) $.Values.unifi.secretKey) }}
{{- end }}
{{- if and $caEnabled (not $u.CaCertificatePath) }}
{{- $_ := set $u "CaCertificatePath" (printf "%s/%s" (include "snat-ip-operator.caCertificateDir" $) $.Values.unifi.caCertificate.key) }}
{{- end }}
{{- $_ := set $p "UniFi" $u }}
{{- end }}
{{- if eq (lower (toString $provider.type)) "vyos" }}
{{- $values := default dict $provider.vyos }}
{{- $v := dict }}
{{- range $key, $property := $vyosKeys }}
{{- if hasKey $values $key }}
{{- $_ := set $v $property (get $values $key) }}
{{- end }}
{{- end }}
{{- if not $v.ApiKeyFile }}
{{- $_ := set $v "ApiKeyFile" (printf "%s/%s" (include "snat-ip-operator.vyosSecretDir" $) $.Values.vyos.secretKey) }}
{{- end }}
{{- if and $vyosCaEnabled (not $v.CaCertificatePath) }}
{{- $_ := set $v "CaCertificatePath" (printf "%s/%s" (include "snat-ip-operator.vyosCaCertificateDir" $) $.Values.vyos.caCertificate.key) }}
{{- end }}
{{- $_ := set $p "VyOS" $v }}
{{- end }}
{{- $_ := set $providers $name $p }}
{{- end }}
{{- end }}
{{- $operator := dict "ClusterName" $clusterName "ResyncInterval" .Values.operator.resyncInterval "Providers" $providers }}
{{- toPrettyJson (dict "SnatOperator" $operator) }}
{{- end }}

{{/*
CEL list of the usernames allowed to change the SNAT annotation.
*/}}
{{- define "snat-ip-operator.portalUsers" -}}
{{- $users := list }}
{{- range .Values.policies.portalServiceAccounts }}
{{- $users = append $users (printf "'system:serviceaccount:%s:%s'" .namespace .name) }}
{{- end }}
{{- printf "[%s]" (join ", " $users) }}
{{- end }}

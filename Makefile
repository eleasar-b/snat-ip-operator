CHART := charts/snat-ip-operator
CHART_CRDS := $(CHART)/files/crds
SCHEMA_DIR := build/schemas

HELM ?= helm
HELM_UNITTEST ?= $(HELM) unittest
KUBECONFORM ?= kubeconform
PYTHON ?= python3
DOTNET ?= dotnet
GEN_DIR := build/gen
KUBERNETES_VERSION ?= 1.33.0

KUBECONFORM_FLAGS := -strict -summary \
	-kubernetes-version $(KUBERNETES_VERSION) \
	-schema-location default \
	-schema-location 'https://raw.githubusercontent.com/yannh/kubernetes-json-schema/master/{{ .NormalizedKubernetesVersion }}/{{ .ResourceKind }}{{ .KindSuffix }}.json' \
	-schema-location '$(SCHEMA_DIR)/{{ .ResourceKind }}_{{ .ResourceAPIVersion }}.json' \
	-schema-location 'https://raw.githubusercontent.com/datreeio/CRDs-catalog/main/{{ .Group }}/{{ .ResourceKind }}_{{ .ResourceAPIVersion }}.json'

.PHONY: crds chart-crds chart-crds-check chart-lint chart-test chart-schemas chart-validate chart-check

## Generate the CRDs in deploy/crds from the entities.
crds:
	$(DOTNET) tool restore
	rm -rf $(GEN_DIR)
	$(DOTNET) kubeops generate operator snat-ip-operator src/SnatIpOperator/SnatIpOperator.csproj --out $(GEN_DIR)
	cp $(GEN_DIR)/snatippools_ipam_ebyte_ch.yaml deploy/crds/snatippools.yaml
	cp $(GEN_DIR)/snatipallocations_ipam_ebyte_ch.yaml deploy/crds/snatipallocations.yaml
	# The generator writes no final newline (.editorconfig wants one)
	sed -i -e '$$a\' deploy/crds/snatippools.yaml deploy/crds/snatipallocations.yaml

## Copy the generated CRDs from deploy/crds into the chart.
chart-crds:
	rm -f $(CHART_CRDS)/*.yaml
	mkdir -p $(CHART_CRDS)
	cp deploy/crds/*.yaml $(CHART_CRDS)/

## Fail if the chart CRDs differ from deploy/crds.
chart-crds-check:
	@diff -r deploy/crds $(CHART_CRDS) || (echo "Chart CRDs are out of date. Run 'make chart-crds'." >&2; exit 1)

chart-lint:
	$(HELM) lint $(CHART) --strict --set operator.clusterName=lint
	$(HELM) lint $(CHART) --strict -f $(CHART)/values-silv.yaml

chart-test:
	$(HELM_UNITTEST) $(CHART)

## JSON schemas of our CRDs for kubeconform.
chart-schemas:
	$(PYTHON) hack/crd-jsonschema.py $(SCHEMA_DIR) deploy/crds/*.yaml

## Render the chart with several value sets and validate the output and the examples.
chart-validate: chart-schemas
	$(HELM) template snat-ip-operator $(CHART) --namespace snat-ip-operator \
		-f $(CHART)/values-silv.yaml | $(KUBECONFORM) $(KUBECONFORM_FLAGS)
	$(HELM) template snat-ip-operator $(CHART) --namespace snat-ip-operator \
		--set operator.clusterName=ci \
		--set unifi.caCertificate.existingConfigMap=unifi-ca \
		--set crds.install=false \
		--set policies.enabled=false | $(KUBECONFORM) $(KUBECONFORM_FLAGS)
	$(KUBECONFORM) $(KUBECONFORM_FLAGS) deploy/crds deploy/examples

chart-check: chart-crds-check chart-lint chart-test chart-validate

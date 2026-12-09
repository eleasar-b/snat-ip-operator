# snat-ip-operator

Kubernetes operator (C#, KubeOps 15, .NET 11) that gives every namespace its own SNAT IP and creates the matching SNAT rules on the firewall. This makes traffic to internal destinations attributable to a namespace, similar to namespace SNAT in NSX/NCP.

Specification: Claude doc "Spec: SNAT-IP-Operator (ipam.ebyte.ch)".

## How it works

1. The portal creates a `CiliumPodIPPool` (name = namespace) with the annotation `ipam.ebyte.ch/snat-ip-pool: <SNATIPPool>`, then the namespace with `ipam.cilium.io/ip-pool: <namespace>`.
2. The operator adds a finalizer to the pool, allocates the lowest free IP from the `SNATIPPool` and creates a `SNATIPAllocation`.
3. It creates one SNAT rule per combination of pod CIDR and target (`SNATIPPool.spec.targets`). The rule description `k8s-snat:<cluster>:<namespace>:<uid>` marks the rule as managed.
4. When the pool is deleted or the annotation is removed, it deletes the rules, quarantines the IP (default 30 days) and removes the allocation.
5. Every 5 minutes it reconciles rules (drift), deletes orphaned rules of its own cluster and releases expired quarantine entries.

The operator never touches rules without a marker or rules of other clusters.

## Resources

| Resource | Scope | Written by |
| --- | --- | --- |
| `SNATIPPool` | Cluster | Platform admins (spec), operator (status) |
| `SNATIPAllocation` | Cluster | Operator only |
| `CiliumPodIPPool` | Cluster | Portal; the operator only patches its finalizer (JSON patch) |

```sh
kubectl get snatpool
kubectl get snatalloc
```

## Firewall providers

| Type | Purpose |
| --- | --- |
| `UniFi` | Private v2 API of the UniFi console (`/proxy/network/v2/api/site/{site}/nat`), API key authentication. The official Integration API does not support NAT rules. |
| `InMemory` | Dry run without a firewall. Rules only live in memory. |

For UniFi, `targets` are the **names** of the networks the traffic goes to. UniFi binds SNAT rules to an outbound network (`out_interface`).

## UniFi API spike

Verify the console behaviour before running the UniFi provider. The script creates a **disabled** rule, updates it and deletes it again:

```sh
export UNIFI_URL=https://10.60.0.1
export UNIFI_API_KEY=...
export OUT_NETWORK=General
export INSECURE=1   # only for self-signed certificates
./spike/unifi-nat-spike.sh
```

Results are written to `spike/output/` (git-ignored).

## Deployment

The operator is installed with the Helm chart in `charts/snat-ip-operator`. Releases (`v*` tags) are published as an OCI artifact to `oci://ghcr.io/eleasar-b/charts/snat-ip-operator`. The chart installs the operator, its RBAC, the CRDs and the ValidatingAdmissionPolicies (Kubernetes 1.30+).

```sh
# The namespace should enforce the restricted Pod Security Standard
kubectl create namespace snat-ip-operator
kubectl label namespace snat-ip-operator pod-security.kubernetes.io/enforce=restricted

# UniFi API key (secret name and key: unifi.existingSecret / unifi.secretKey)
kubectl -n snat-ip-operator create secret generic snat-ip-operator-unifi --from-literal=api-key='...'

# Image pull secret: the image ghcr.io/eleasar-b/snat-ip-operator is private
kubectl -n snat-ip-operator create secret docker-registry ghcr-pull \
  --docker-server=ghcr.io --docker-username=<user> --docker-password=<token>

# From a release
helm upgrade --install snat-ip-operator oci://ghcr.io/eleasar-b/charts/snat-ip-operator \
  --version 0.1.0 --namespace snat-ip-operator -f my-values.yaml

# From the repository (PoC cluster silv)
helm upgrade --install snat-ip-operator charts/snat-ip-operator \
  --namespace snat-ip-operator -f charts/snat-ip-operator/values-silv.yaml

# Dry run with the InMemory provider (needs a provider named dry-run)
kubectl apply -f deploy/examples/snatippool.yaml
kubectl apply -f deploy/examples/namespace.yaml
kubectl get snatalloc team-a -o yaml
```

### Values

| Value | Default | Description |
| --- | --- | --- |
| `image.repository` | `ghcr.io/eleasar-b/snat-ip-operator` | Operator image |
| `image.tag` | chart `appVersion` | Image tag |
| `image.pullPolicy` | `IfNotPresent` | Image pull policy |
| `image.imagePullSecrets` | `[]` | Pull secrets (list of `name` entries) |
| `operator.clusterName` | required | Cluster identifier in the rule description, unique per firewall |
| `operator.resyncInterval` | `00:05:00` | Drift correction, orphan cleanup and quarantine expiry interval |
| `operator.providers` | `{}` | Firewall providers by name (`SNATIPPool.spec.providerRef`), see below |
| `unifi.existingSecret` | `snat-ip-operator-unifi` | Secret with the UniFi API key, mounted at `/var/run/secrets/unifi` |
| `unifi.secretKey` | `api-key` | Key of the API key in that secret |
| `unifi.caCertificate.existingSecret` / `existingConfigMap` | empty | Optional CA (PEM) for the console certificate, mounted at `/var/run/secrets/unifi-ca` |
| `unifi.caCertificate.key` | `ca.crt` | Key of the CA certificate |
| `policies.enabled` | `true` | Install the ValidatingAdmissionPolicies |
| `policies.portalServiceAccounts` | `paas-portal/paas-portal` | Service accounts (`namespace`, `name`) allowed to set the SNAT annotation |
| `policies.allowSystemMasters` | `true` | Also allow `system:masters` to set the SNAT annotation |
| `crds.install` | `true` | Install the CRDs (kept on `helm uninstall`) |
| `serviceAccount.create` / `name` / `annotations` | `true` / release name / `{}` | Service account |

`replicaCount`, `resources`, `podSecurityContext`, `securityContext`, `nodeSelector`, `tolerations`, `affinity`, `podAnnotations` and `podLabels` work as usual. All values are validated by `values.schema.json`.

Providers use camelCase keys like the rest of the chart. The chart maps them to the PascalCase properties of `SnatOperator.Providers` in `appsettings.json`:

```yaml
operator:
  providers:
    unifi-silv:
      type: UniFi
      unifi:
        baseUrl: https://10.60.0.1
        site: default
        insecureSkipTlsVerify: false
        # apiKeyFile, caCertificatePath and timeout (TimeSpan) are optional
    dry-run:
      type: InMemory
```

For UniFi providers the chart sets `unifi.apiKeyFile` to `/var/run/secrets/unifi/<unifi.secretKey>` and, if a CA is configured, `unifi.caCertificatePath`, unless the provider sets them itself. The whole secret is mounted, so several UniFi providers can use different keys of the same secret via `apiKeyFile`.

Also check: the `CiliumPodIPPool` apiVersion (`cilium.io/v2alpha1`) must match your Cilium version; otherwise change it in `Entities/V2Alpha1CiliumPodIpPool.cs`.

### Migrating from the kustomize manifests

Helm does not adopt existing resources. Before the first `helm install`, delete the operator resources that were applied with `kubectl apply -k deploy/` (Deployment, ConfigMap, ServiceAccount, RBAC and the ValidatingAdmissionPolicies and bindings), but **not** the CRDs: deleting them deletes all `SNATIPPool` and `SNATIPAllocation` objects. Let Helm adopt the CRDs instead:

```sh
for crd in snatippools.ipam.ebyte.ch snatipallocations.ipam.ebyte.ch; do
  kubectl label crd "$crd" app.kubernetes.io/managed-by=Helm --overwrite
  kubectl annotate crd "$crd" meta.helm.sh/release-name=snat-ip-operator \
    meta.helm.sh/release-namespace=snat-ip-operator --overwrite
done
```

## Development

```sh
dotnet test --solution SnatIpOperator.slnx

# Regenerate CRDs after changing the entities
dotnet tool restore
dotnet kubeops generate operator snat-ip-operator src/SnatIpOperator/SnatIpOperator.csproj --out /tmp/gen
cp /tmp/gen/snatippools_ipam_ebyte_ch.yaml deploy/crds/snatippools.yaml
cp /tmp/gen/snatipallocations_ipam_ebyte_ch.yaml deploy/crds/snatipallocations.yaml

# Copy the CRDs into the chart (CI fails if they differ)
make chart-crds

# Chart checks: CRD diff, helm lint, helm-unittest, kubeconform (needs helm, helm-unittest, kubeconform, python3 with PyYAML)
make chart-check
```

Conventions: see `CLAUDE.md` (English only, Allman braces).

## Known limitations (PoC)

- The UniFi implementation is based on open-source clients of the v2 API and has not yet been tested against a real console (see spike).
- Single active instance (leader election); allocation is serialized by a process-wide lock.
- If a `SNATIPPool` is deleted while allocations still reference it, their rules remain until another pool using the same provider runs the orphan cleanup.
- Destinations in the same VLAN as the node are reached without the gateway; that traffic is not translated.

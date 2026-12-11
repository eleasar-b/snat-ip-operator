# snat-ip-operator

Kubernetes operator (C#, KubeOps 15, .NET 11) that gives every namespace its own SNAT IP and creates the matching SNAT rules on the firewall. This makes traffic to internal destinations attributable to a namespace, similar to namespace SNAT in NSX/NCP.

Specification: Claude doc "Spec: SNAT-IP-Operator (ipam.ebyte.ch)".

## How it works

1. The portal creates a `CiliumPodIPPool` (name = namespace) with the annotation `ipam.ebyte.ch/snat-ip-pool: <SNATIPPool>`, then the namespace with `ipam.cilium.io/ip-pool: <namespace>`.
2. The operator adds a finalizer to the pool, allocates the lowest free IP of every address family of the `SNATIPPool` and creates a `SNATIPAllocation` (`spec.ip` for IPv4, `spec.ipv6` for IPv6).
3. It creates one SNAT rule per combination of pod CIDR and target (`SNATIPPool.spec.targets`). IPv4 pod CIDRs are translated to the IPv4 SNAT address, IPv6 pod CIDRs to the IPv6 SNAT address. The rule description `k8s-snat:<cluster>:<namespace>:<uid>` marks the rule as managed.
4. When the pool is deleted or the annotation is removed, it deletes the rules, quarantines the IPs (default 30 days) and removes the allocation.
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

### Dual-stack

`SNATIPPool.spec.cidrs` and `spec.reserved` accept IPv4 and IPv6 entries. The address families present in the pool decide what a namespace gets:

| `spec.cidrs` | `SNATIPAllocation` | Translated pod CIDRs |
| --- | --- | --- |
| IPv4 only | `spec.ip` | `CiliumPodIPPool.spec.ipv4.cidrs` |
| IPv6 only | `spec.ipv6` | `CiliumPodIPPool.spec.ipv6.cidrs` |
| IPv4 and IPv6 | `spec.ip` and `spec.ipv6` | both |

```yaml
apiVersion: ipam.ebyte.ch/v1alpha1
kind: SNATIPPool
metadata:
  name: general
spec:
  cidrs:
    - 10.64.0.0/24
    - 2001:db8:64::/120
  reserved:
    - 10.64.0.1
  targets:
    - General
  providerRef: unifi-silv
```

- IPv4: the network and broadcast addresses are skipped for prefixes shorter than /31. IPv6: the subnet-router anycast address (all host bits zero) is skipped for prefixes shorter than /127.
- `status.capacity` is the number of namespaces the pool can serve, i.e. the smallest capacity of its address families (capped at 2147483647). The `PoolExhausted` condition lists the free addresses per family.
- Adding IPv6 CIDRs to an existing IPv4 pool gives every existing allocation an IPv6 address on its next reconcile (and vice versa). Addresses that are set are immutable.
- Pod CIDRs of a family the allocation has no address for are not translated. The `Ready` condition of the allocation says so.
- A `CiliumPodIPPool` with the SNAT annotation needs `spec.ipv4.cidrs`, `spec.ipv6.cidrs` or both (ValidatingAdmissionPolicy `snat-podippool-cidrs`, which replaces `snat-podippool-ipv4-only`).

## Firewall providers

| Type | Purpose |
| --- | --- |
| `UniFi` | Private v2 API of the UniFi console (`/proxy/network/v2/api/site/{site}/nat`), API key authentication. The official Integration API does not support NAT rules. |
| `VyOS` | VyOS HTTP API (`service https api`: `/retrieve`, `/configure`, `/config-file`), API key authentication. |
| `InMemory` | Dry run without a firewall. Rules only live in memory. |

For UniFi, `targets` are the **names** of the networks the traffic goes to. UniFi binds SNAT rules to an outbound network (`out_interface`). A UniFi SNAT rule covers one address family (`ip_version` `IPV4` or `IPV6`), so a dual-stack namespace gets one rule per pod CIDR and target in each family. Addresses are compared in canonical form, so a console that rewrites IPv6 notation causes no drift.

### VyOS

VyOS rules have no object IDs, so the rule number is the ID (`nat:5000` for IPv4 in `nat source rule`, `nat66:5000` for IPv6 in `nat66 source rule`). Ownership works as for UniFi: only rules with the operator marker in their `description` are listed, changed or deleted, so no state is kept outside the firewall.

- **Reserved range:** new rules get the lowest free number in `vyos.ruleNumberFrom`..`vyos.ruleNumberTo` (default 5000-5999). Numbers used by any rule, managed or not, are skipped. Nobody else may create rules in that range: between reading the configuration and committing, a manually created rule with the same number would be merged with the operator's rule. The operator refuses to change or delete a rule without its marker.
- **Order:** VyOS evaluates source NAT rules by number, so the range must come before any general masquerade rule.
- **Several clusters on one router:** give each cluster its own range.
- **Targets** are outbound interface names (`eth0`, `bond0.20`), or `group:<name>` for an interface group. `nat66` supports interface names only.
- **Transactions:** a create, an update (delete and set of the whole rule) and a delete are each one `/configure` request, which VyOS commits as one transaction. Afterwards the operator saves the configuration (`/config-file` `save`) so the rules survive a reboot. Set `vyos.saveConfig: false` to persist manually.
- **IPv6:** `nat66 source rule N translation address` takes a single address, so dual-stack works like UniFi: one rule per pod CIDR and target in each family.
- Commit-confirm is not used: its default action on timeout is a reboot.
- Rule numbers outside the range that carry a marker (e.g. after the range was changed) are still managed and cleaned up.

Enable the API on the router:

```
set service https api keys id snat-ip-operator key '<api-key>'
commit
save
```

Current rolling and Stream releases also need `set service https api rest`; VyOS 1.4 and 1.5 do not have that node. The provider needs VyOS 1.4 or newer (`outbound-interface name` syntax).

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

# VyOS API key, only for VyOS providers (vyos.existingSecret / vyos.secretKey)
kubectl -n snat-ip-operator create secret generic snat-ip-operator-vyos --from-literal=api-key='...'

# Image pull secret: the image ghcr.io/eleasar-b/snat-ip-operator is private
kubectl -n snat-ip-operator create secret docker-registry ghcr-pull \
  --docker-server=ghcr.io --docker-username=<user> --docker-password=<token>

# From a release
helm upgrade --install snat-ip-operator oci://ghcr.io/eleasar-b/charts/snat-ip-operator \
  --version 0.3.0 --namespace snat-ip-operator -f my-values.yaml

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
| `vyos.existingSecret` | `snat-ip-operator-vyos` | Secret with the VyOS API key, mounted at `/var/run/secrets/vyos` if a VyOS provider exists |
| `vyos.secretKey` | `api-key` | Key of the API key in that secret |
| `vyos.caCertificate.existingSecret` / `existingConfigMap` | empty | Optional CA (PEM) for the router certificate, mounted at `/var/run/secrets/vyos-ca` |
| `vyos.caCertificate.key` | `ca.crt` | Key of the CA certificate |
| `policies.enabled` | `true` | Install the ValidatingAdmissionPolicies |
| `policies.portalServiceAccounts` | `paas-portal/paas-portal` | Service accounts (`namespace`, `name`) allowed to set the SNAT annotation |
| `policies.allowSystemMasters` | `true` | Also allow `system:masters` to set the SNAT annotation |
| `crds.install` | `true` | Install the CRDs (kept on `helm uninstall`) |
| `serviceAccount.create` / `name` / `annotations` | `true` / release name / `{}` | Service account |
| `hostNetwork` | `false` | Run the operator in the node's network namespace, see [Host network](#host-network) |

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
    vyos-lab:
      type: VyOS
      vyos:
        baseUrl: https://10.60.0.2
        ruleNumberFrom: 5000   # reserved range, default 5000-5999
        ruleNumberTo: 5999
        saveConfig: true       # default
        # apiKeyFile, caCertificatePath, insecureSkipTlsVerify and timeout (default 00:01:00) are optional
    dry-run:
      type: InMemory
```

For UniFi providers the chart sets `unifi.apiKeyFile` to `/var/run/secrets/unifi/<unifi.secretKey>` and, if a CA is configured, `unifi.caCertificatePath`, unless the provider sets them itself. VyOS providers get `vyos.apiKeyFile` and `vyos.caCertificatePath` the same way from the `vyos` values. The whole secret is mounted, so several UniFi providers can use different keys of the same secret via `apiKeyFile`.

### Host network

If the firewall API cannot be reached from pod IPs (for example because the console does not route back to the pod CIDRs), set `hostNetwork: true`. The operator then uses the node's network and IP, and the chart sets `dnsPolicy: ClusterFirstWithHostNet` so cluster DNS keeps working.

- The operator opens no listening ports (no metrics, health or webhook endpoints), so several replicas on the same node do not conflict. Use `affinity` to spread replicas if you want them on different nodes.
- Pod Security `baseline` and `restricted` forbid `hostNetwork`. Label the release namespace with `pod-security.kubernetes.io/enforce=privileged`; the container keeps its restricted security context (non-root, no capabilities, read-only root filesystem).
- The firewall sees the node IP as the source, so allow the node IPs on the console.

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

# Regenerate deploy/crds after changing the entities (CI fails if they differ and uploads
# the generated CRDs as the artifact "generated-crds")
make crds

# Copy the CRDs into the chart (CI fails if they differ)
make chart-crds

# Chart checks: CRD diff, helm lint, helm-unittest, kubeconform (needs helm, helm-unittest, kubeconform, python3 with PyYAML)
make chart-check
```

Conventions: see `CLAUDE.md` (English only, Allman braces).

## Known limitations (PoC)

- The UniFi implementation is based on open-source clients of the v2 API and has not yet been tested against a real console (see spike).
- The VyOS implementation follows the documented HTTP API and the vyos-1x sources and has not yet been tested against a real router.
- Single active instance (leader election); allocation is serialized by a process-wide lock.
- If a `SNATIPPool` is deleted while allocations still reference it, their rules remain until another pool using the same provider runs the orphan cleanup.
- Destinations in the same VLAN as the node are reached without the gateway; that traffic is not translated.
- Removing an address family from a `SNATIPPool` does not release the addresses of that family that are already allocated; their rules stay in place. Recreate the allocations (remove and set the annotation again) to release them.

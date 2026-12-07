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

```sh
# Image: CI builds ghcr.io/eleasar-b/snat-ip-operator:main (private, needs an imagePullSecret)
kubectl apply -k deploy/
kubectl -n snat-ip-operator create secret generic snat-ip-operator-unifi --from-literal=api-key='...'

# Dry run with the InMemory provider
kubectl apply -f deploy/examples/snatippool.yaml
kubectl apply -f deploy/examples/namespace.yaml
kubectl get snatalloc team-a -o yaml
```

Adjust:

- `deploy/operator/configmap.yaml`: `ClusterName`, provider URL, site.
- `deploy/policies/annotation-owner.yaml`: the portal's service account.
- The `CiliumPodIPPool` apiVersion (`cilium.io/v2alpha1`) must match your Cilium version; otherwise change it in `Entities/V2Alpha1CiliumPodIpPool.cs`.

## Development

```sh
dotnet test --solution SnatIpOperator.slnx

# Regenerate CRDs after changing the entities
dotnet tool restore
dotnet kubeops generate operator snat-ip-operator src/SnatIpOperator/SnatIpOperator.csproj --out /tmp/gen
cp /tmp/gen/snatippools_ipam_ebyte_ch.yaml deploy/crds/snatippools.yaml
cp /tmp/gen/snatipallocations_ipam_ebyte_ch.yaml deploy/crds/snatipallocations.yaml
```

Conventions: see `CLAUDE.md` (English only, Allman braces).

## Known limitations (PoC)

- The UniFi implementation is based on open-source clients of the v2 API and has not yet been tested against a real console (see spike).
- Single active instance (leader election); allocation is serialized by a process-wide lock.
- If a `SNATIPPool` is deleted while allocations still reference it, their rules remain until another pool using the same provider runs the orphan cleanup.
- Destinations in the same VLAN as the node are reached without the gateway; that traffic is not translated.

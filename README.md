# snat-ip-operator

Kubernetes-Operator (C#, KubeOps 15, .NET 11), der jedem Namespace eine eigene SNAT-IP gibt und die passenden SNAT-Regeln auf der Firewall anlegt. Damit lässt sich Traffic auf internen Zielen einem Namespace zuordnen, ähnlich wie Namespace-SNAT bei NSX/NCP.

Spezifikation: siehe Claude-Doc „Spec: SNAT-IP-Operator (ipam.ebyte.ch)“.

## Ablauf

1. Das Portal legt einen `CiliumPodIPPool` (Name = Namespace) mit der Annotation `ipam.ebyte.ch/snat-ip-pool: <SNATIPPool>` an, danach den Namespace mit `ipam.cilium.io/ip-pool: <Namespace>`.
2. Der Operator setzt einen Finalizer auf den Pool, vergibt die niedrigste freie IP aus dem `SNATIPPool` und legt eine `SNATIPAllocation` an.
3. Für jede Kombination aus Pod-CIDR und Ziel (`SNATIPPool.spec.targets`) legt er eine SNAT-Regel an. Die Regelbeschreibung `k8s-snat:<cluster>:<namespace>:<uid>` markiert sie als verwaltet.
4. Wird der Pool gelöscht oder die Annotation entfernt, löscht er die Regeln, legt die IP in Quarantäne (Default 30 Tage) und entfernt die Allocation.
5. Alle 5 Minuten gleicht er Regeln ab (Drift), löscht verwaiste Regeln des eigenen Clusters und lässt abgelaufene Quarantäne frei.

Regeln ohne Markierung und Regeln anderer Cluster fasst der Operator nie an.

## Ressourcen

| Ressource | Scope | Wer schreibt |
| --- | --- | --- |
| `SNATIPPool` | Cluster | Plattform-Admins (Spec), Operator (Status) |
| `SNATIPAllocation` | Cluster | nur Operator |
| `CiliumPodIPPool` | Cluster | Portal; Operator nur den Finalizer per JSON-Patch |

```sh
kubectl get snatpool
kubectl get snatalloc
```

## Firewall-Provider

| Typ | Zweck |
| --- | --- |
| `UniFi` | Private v2-API der UniFi-Konsole (`/proxy/network/v2/api/site/{site}/nat`), Auth per API-Key. Die offizielle Integration API kann keine NAT-Regeln. |
| `InMemory` | Trockenlauf ohne Firewall. Regeln leben nur im Speicher. |

`targets` sind bei UniFi die **Namen** der Netzwerke, in die der Traffic geht. UniFi bindet SNAT-Regeln an ein ausgehendes Netzwerk (`out_interface`).

## Spike UniFi-API

Bevor der UniFi-Provider produktiv läuft, das Verhalten der Konsole prüfen. Das Skript legt eine **deaktivierte** Regel an, ändert sie und löscht sie wieder:

```sh
export UNIFI_URL=https://10.60.0.1
export UNIFI_API_KEY=...
export OUT_NETWORK=General
export INSECURE=1   # nur bei selbstsigniertem Zertifikat
./spike/unifi-nat-spike.sh
```

Die Ausgabe landet in `spike/output/` (nicht im Git).

## Deployment

```sh
# Image: CI baut ghcr.io/eleasar-b/snat-ip-operator:main (privat, imagePullSecret nötig)
kubectl apply -k deploy/
kubectl -n snat-ip-operator create secret generic snat-ip-operator-unifi --from-literal=api-key='...'

# Trockenlauf mit InMemory-Provider
kubectl apply -f deploy/examples/snatippool.yaml
kubectl apply -f deploy/examples/namespace.yaml
kubectl get snatalloc team-a -o yaml
```

Anpassen:

- `deploy/operator/configmap.yaml`: `ClusterName`, Provider-URL, Site.
- `deploy/policies/annotation-owner.yaml`: Service Account des Portals.
- `apiVersion` von `CiliumPodIPPool` (`cilium.io/v2alpha1`) passt zur Cilium-Version? Sonst in `Entities/V2Alpha1CiliumPodIpPool.cs` ändern.

## Entwicklung

```sh
dotnet test --solution SnatIpOperator.slnx

# CRDs nach Änderungen an den Entities neu erzeugen
dotnet tool restore
dotnet kubeops generate operator snat-ip-operator src/SnatIpOperator/SnatIpOperator.csproj --out /tmp/gen
cp /tmp/gen/snatippools_ipam_ebyte_ch.yaml deploy/crds/snatippools.yaml
cp /tmp/gen/snatipallocations_ipam_ebyte_ch.yaml deploy/crds/snatipallocations.yaml
```

Code-Stil: Allman, siehe `.editorconfig`.

## Bekannte Grenzen (PoC)

- Die UniFi-Implementierung basiert auf Open-Source-Clients der v2-API und ist gegen die echte Konsole noch nicht getestet (Spike).
- Nur eine aktive Instanz (Leader Election), die Vergabe ist über einen prozessweiten Lock serialisiert.
- Wird ein `SNATIPPool` gelöscht, solange Allocations darauf zeigen, bleiben deren Regeln bestehen, bis ein anderer Pool mit demselben Provider den Orphan-Abgleich macht.
- Ziele im selben VLAN wie der Node erreicht ein Pod ohne Gateway; dieser Traffic wird nicht übersetzt.

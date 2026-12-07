#!/usr/bin/env bash
# Spike: Kann der Operator SNAT-Regeln per API-Key über die private v2-API anlegen, lesen, ändern und löschen?
#
# Die Regel wird DEAKTIVIERT angelegt und am Ende wieder gelöscht. Der Traffic ändert sich nicht.
#
# Voraussetzungen: bash, curl, jq
#
# Verwendung:
#   export UNIFI_URL=https://10.60.0.1
#   export UNIFI_API_KEY=...            # Control Plane > Integrations > API Key
#   export OUT_NETWORK=General          # Name eines Netzwerks (VLAN) auf dem Gateway
#   export SOURCE_CIDR=10.62.20.0/26    # Beispiel-Pod-CIDR
#   export SNAT_IP=10.64.0.5            # Beispiel-SNAT-IP
#   export INSECURE=1                   # nur falls das Zertifikat selbstsigniert ist
#   ./spike/unifi-nat-spike.sh
#
# Ergebnis: spike/output/*.json und eine Zusammenfassung auf stdout. Bitte den ganzen Ordner zurückschicken
# (der API-Key steht in keiner Datei).

set -uo pipefail

: "${UNIFI_URL:?UNIFI_URL fehlt}"
: "${UNIFI_API_KEY:?UNIFI_API_KEY fehlt}"
: "${OUT_NETWORK:?OUT_NETWORK fehlt}"
SITE="${UNIFI_SITE:-default}"
SOURCE_CIDR="${SOURCE_CIDR:-10.62.20.0/26}"
SNAT_IP="${SNAT_IP:-10.64.0.5}"
MARKER="k8s-snat:spike:spike:$(date +%s)"

OUT="$(dirname "$0")/output"
mkdir -p "$OUT"

CURL_OPTS=(-sS -H "X-API-KEY: ${UNIFI_API_KEY}" -H "Accept: application/json" -H "Content-Type: application/json")
if [[ "${INSECURE:-0}" == "1" ]]; then
  CURL_OPTS+=(-k)
fi

NAT="${UNIFI_URL%/}/proxy/network/v2/api/site/${SITE}/nat"
NETWORKS="${UNIFI_URL%/}/proxy/network/api/s/${SITE}/rest/networkconf"

# call <name> <method> <url> [body]  -> schreibt output/<name>.json, gibt HTTP-Status aus
call() {
  local name="$1" method="$2" url="$3" body="${4:-}"
  local args=("${CURL_OPTS[@]}" -X "$method" -o "$OUT/$name.json" -w "%{http_code}")
  if [[ -n "$body" ]]; then
    printf '%s' "$body" > "$OUT/$name.request.json"
    args+=(--data-binary "@$OUT/$name.request.json")
  fi
  curl "${args[@]}" "$url"
}

step() {
  printf '%-28s %s\n' "$1" "$2"
}

# 1. Netzwerke lesen und Ziel-ID auflösen
status=$(call 01-networks GET "$NETWORKS")
step "1 Netzwerke lesen" "HTTP $status"
NETWORK_ID=$(jq -r --arg n "$OUT_NETWORK" '(.data // .)[] | select(.name == $n) | ._id' "$OUT/01-networks.json" 2>/dev/null | head -1)
if [[ -z "$NETWORK_ID" ]]; then
  step "  Netzwerk '$OUT_NETWORK'" "NICHT GEFUNDEN. Vorhanden: $(jq -r '[(.data // .)[].name] | join(", ")' "$OUT/01-networks.json" 2>/dev/null)"
  exit 1
fi
step "  Netzwerk '$OUT_NETWORK'" "_id=$NETWORK_ID"

# 2. NAT-Regeln lesen
status=$(call 02-nat-list GET "$NAT")
step "2 NAT-Regeln lesen" "HTTP $status, $(jq 'if type=="array" then length else (.data|length) end' "$OUT/02-nat-list.json" 2>/dev/null) Regel(n)"
NEXT_INDEX=$(jq '[(if type=="array" then . else .data end)[] | select(.is_predefined != true) | (.rule_index // 0)] | (max // 0) + 1' "$OUT/02-nat-list.json")

# 3. Deaktivierte SNAT-Regel anlegen (Quelle als CIDR)
BODY=$(jq -n \
  --arg d "$MARKER" --arg net "$NETWORK_ID" --arg ip "$SNAT_IP" --arg src "$SOURCE_CIDR" --argjson idx "$NEXT_INDEX" \
  '{type:"SNAT", description:$d, enabled:false, exclude:false, logging:false, protocol:"all", ip_version:"IPV4",
    ip_address:$ip, out_interface:$net, rule_index:$idx, setting_preference:"manual", is_predefined:false,
    source_filter:{filter_type:"ADDRESS_AND_PORT", address:$src, invert_address:false, invert_port:false},
    destination_filter:{filter_type:"NONE", invert_address:false, invert_port:false}}')
status=$(call 03-create POST "$NAT" "$BODY")
step "3 SNAT anlegen (CIDR)" "HTTP $status"

# 4. Wieder lesen und Regel finden
status=$(call 04-nat-after-create GET "$NAT")
RULE=$(jq -c --arg d "$MARKER" '(if type=="array" then . else .data end)[] | select(.description == $d)' "$OUT/04-nat-after-create.json")
RULE_ID=$(jq -r '._id // empty' <<< "$RULE")
if [[ -z "$RULE_ID" ]]; then
  step "4 Regel wiederfinden" "NICHT GEFUNDEN (HTTP $status). Siehe 03-create.json"
  exit 1
fi
printf '%s\n' "$RULE" > "$OUT/04-rule.json"
step "4 Regel wiederfinden" "_id=$RULE_ID, source=$(jq -r '.source_filter.address' <<< "$RULE"), ip=$(jq -r '.ip_address' <<< "$RULE")"

# 5. Ganzes Dokument mit geänderter SNAT-IP zurückschreiben (PUT)
UPDATED=$(jq -c '.ip_address = "'"${SNAT_IP%.*}.$(( ${SNAT_IP##*.} + 1 ))"'"' <<< "$RULE")
status=$(call 05-update PUT "$NAT/$RULE_ID" "$UPDATED")
step "5 Regel ändern (PUT)" "HTTP $status"
call 05-nat-after-update GET "$NAT" > /dev/null
step "  neue SNAT-IP" "$(jq -r --arg id "$RULE_ID" '(if type=="array" then . else .data end)[] | select(._id == $id) | .ip_address' "$OUT/05-nat-after-update.json")"

# 6. Löschen und prüfen
status=$(call 06-delete DELETE "$NAT/$RULE_ID")
step "6 Regel löschen" "HTTP $status"
call 06-nat-after-delete GET "$NAT" > /dev/null
LEFT=$(jq --arg id "$RULE_ID" '[(if type=="array" then . else .data end)[] | select(._id == $id)] | length' "$OUT/06-nat-after-delete.json")
step "  noch vorhanden" "$LEFT"

echo
echo "Fertig. Bitte den Ordner $OUT zurückschicken."

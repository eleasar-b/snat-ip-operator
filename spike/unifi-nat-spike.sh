#!/usr/bin/env bash
# Spike: can the operator create, read, update and delete SNAT rules via the private v2 API using an API key?
#
# The rule is created DISABLED and deleted at the end. Traffic is not affected.
#
# Requirements: bash, curl, jq
#
# Usage:
#   export UNIFI_URL=https://10.60.0.1
#   export UNIFI_API_KEY=...            # Control Plane > Integrations > API Key
#   export OUT_NETWORK=General          # name of a network (VLAN) on the gateway
#   export SOURCE_CIDR=10.62.20.0/26    # example pod CIDR
#   export SNAT_IP=10.64.0.5            # example SNAT IP
#   export INSECURE=1                   # only if the certificate is self-signed
#   ./spike/unifi-nat-spike.sh
#
# Output: spike/output/*.json and a summary on stdout. The API key is not written to any file.

set -uo pipefail

: "${UNIFI_URL:?UNIFI_URL is missing}"
: "${UNIFI_API_KEY:?UNIFI_API_KEY is missing}"
: "${OUT_NETWORK:?OUT_NETWORK is missing}"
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

# call <name> <method> <url> [body]  -> writes output/<name>.json, prints the HTTP status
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

# 1. Read networks and resolve the target ID
status=$(call 01-networks GET "$NETWORKS")
step "1 read networks" "HTTP $status"
NETWORK_ID=$(jq -r --arg n "$OUT_NETWORK" '(.data // .)[] | select(.name == $n) | ._id' "$OUT/01-networks.json" 2>/dev/null | head -1)
if [[ -z "$NETWORK_ID" ]]; then
  step "  network '$OUT_NETWORK'" "NOT FOUND. Available: $(jq -r '[(.data // .)[].name] | join(", ")' "$OUT/01-networks.json" 2>/dev/null)"
  exit 1
fi
step "  network '$OUT_NETWORK'" "_id=$NETWORK_ID"

# 2. Read NAT rules
status=$(call 02-nat-list GET "$NAT")
step "2 read NAT rules" "HTTP $status, $(jq 'if type=="array" then length else (.data|length) end' "$OUT/02-nat-list.json" 2>/dev/null) rule(s)"
NEXT_INDEX=$(jq '[(if type=="array" then . else .data end)[] | select(.is_predefined != true) | (.rule_index // 0)] | (max // 0) + 1' "$OUT/02-nat-list.json")

# 3. Create a disabled SNAT rule (source as CIDR)
BODY=$(jq -n \
  --arg d "$MARKER" --arg net "$NETWORK_ID" --arg ip "$SNAT_IP" --arg src "$SOURCE_CIDR" --argjson idx "$NEXT_INDEX" \
  '{type:"SNAT", description:$d, enabled:false, exclude:false, logging:false, protocol:"all", ip_version:"IPV4",
    ip_address:$ip, out_interface:$net, rule_index:$idx, setting_preference:"manual", is_predefined:false,
    source_filter:{filter_type:"ADDRESS_AND_PORT", address:$src, invert_address:false, invert_port:false},
    destination_filter:{filter_type:"NONE", invert_address:false, invert_port:false}}')
status=$(call 03-create POST "$NAT" "$BODY")
step "3 create SNAT (CIDR)" "HTTP $status"

# 4. Read again and find the rule
status=$(call 04-nat-after-create GET "$NAT")
RULE=$(jq -c --arg d "$MARKER" '(if type=="array" then . else .data end)[] | select(.description == $d)' "$OUT/04-nat-after-create.json")
RULE_ID=$(jq -r '._id // empty' <<< "$RULE")
if [[ -z "$RULE_ID" ]]; then
  step "4 find rule" "NOT FOUND (HTTP $status). See 03-create.json"
  exit 1
fi
printf '%s\n' "$RULE" > "$OUT/04-rule.json"
step "4 find rule" "_id=$RULE_ID, source=$(jq -r '.source_filter.address' <<< "$RULE"), ip=$(jq -r '.ip_address' <<< "$RULE")"

# 5. Send the whole document back with a different SNAT IP (PUT)
UPDATED=$(jq -c '.ip_address = "'"${SNAT_IP%.*}.$(( ${SNAT_IP##*.} + 1 ))"'"' <<< "$RULE")
status=$(call 05-update PUT "$NAT/$RULE_ID" "$UPDATED")
step "5 update rule (PUT)" "HTTP $status"
call 05-nat-after-update GET "$NAT" > /dev/null
step "  new SNAT IP" "$(jq -r --arg id "$RULE_ID" '(if type=="array" then . else .data end)[] | select(._id == $id) | .ip_address' "$OUT/05-nat-after-update.json")"

# 6. Delete and verify
status=$(call 06-delete DELETE "$NAT/$RULE_ID")
step "6 delete rule" "HTTP $status"
call 06-nat-after-delete GET "$NAT" > /dev/null
LEFT=$(jq --arg id "$RULE_ID" '[(if type=="array" then . else .data end)[] | select(._id == $id)] | length' "$OUT/06-nat-after-delete.json")
step "  still present" "$LEFT"

echo
echo "Done. Results are in $OUT."

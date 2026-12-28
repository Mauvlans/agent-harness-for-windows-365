#!/usr/bin/env bash
# Guided Azure install for Agent Harness for Windows 365 (README "Getting started: deploy on Azure").
#
#   bash infra/azure/deploy.sh            # guided install, or resume where you left off
#   bash infra/azure/deploy.sh --update   # move to the newest image and redeploy with your saved answers
#
# Needs: bash, Azure CLI (signed in with `az login`), and this repository checked out.
# Answers are saved (no secrets) in ~/.agent-harness/<resource group>.env so you can stop and resume.
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
TEMPLATE="$REPO_ROOT/infra/azure/studio.bicep"
STATE_DIR="$HOME/.agent-harness"
LEGACY_STATE_DIR="$HOME/.mauvtek-studio"   # answers saved before the rename to Agent Harness
GUID_RE='^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$'
MODE="install"
case "${1:-}" in
  --update) MODE="update" ;;
  -h|--help) sed -n '2,9p' "$0"; exit 0 ;;
  "") ;;
  *) echo "Unknown option: $1 (use --update or --help)" >&2; exit 2 ;;
esac

bold() { printf '\n\033[1m%s\033[0m\n' "$*"; }
info() { printf '  %s\n' "$*"; }
fail() { printf '\n\033[31mStopped:\033[0m %s\n' "$*" >&2; exit 1; }

# ask VAR "Question" "default" [validator]  — keeps a saved answer as the default.
ask() {
  local var="$1" question="$2" default="${!1:-${3:-}}" check="${4:-}" answer
  while true; do
    if [[ -n "$default" ]]; then read -r -p "  $question [$default]: " answer || true; answer="${answer:-$default}"
    else read -r -p "  $question: " answer || true; fi
    answer="${answer#"${answer%%[![:space:]]*}"}"; answer="${answer%"${answer##*[![:space:]]}"}"
    if [[ -z "$answer" ]]; then info "An answer is required."; continue; fi
    if [[ -n "$check" ]] && ! "$check" "$answer"; then continue; fi
    printf -v "$var" '%s' "$answer"; save_state; return
  done
}
confirm() { local a; read -r -p "  $1 [Y/n]: " a || true; [[ -z "$a" || "$a" =~ ^[Yy] ]]; }

is_guid() { [[ "$1" =~ $GUID_RE ]] || { info "That is not an ID (expected xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx)."; return 1; }; }
is_rg() { [[ "$1" =~ ^[-_.()a-zA-Z0-9]{1,90}$ ]] || { info "Use letters, numbers, - _ . ( ) only."; return 1; }; }
is_prefix() { [[ "$1" =~ ^[a-z][a-z0-9]{2,11}$ ]] || { info "Use 3-12 lowercase letters/numbers, starting with a letter."; return 1; }; }
is_acr() { [[ "$1" =~ ^[a-z0-9]{5,50}$ ]] || { info "Use 5-50 lowercase letters/numbers."; return 1; }; }
is_location() {
  [[ "$(az account list-locations --query "length([?name=='$1'])" -o tsv 2>/dev/null)" == 1 ]] && return 0
  info "Unknown Azure region. Examples: westus3, centralus, eastus2."; return 1
}
is_people() {
  local item
  for item in ${1//,/ }; do
    [[ "$item" =~ $GUID_RE || "$item" == *@* ]] || { info "'$item' is not an email address or object ID."; return 1; }
  done
}

STATE_KEYS=(SUBSCRIPTION RG LOCATION PREFIX IMAGE_SOURCE ACR ORG IMAGE STUDIO_URL MI_PRINCIPAL LAYOUT TENANT_SETUP NAME AGENT_UPN USAGE_LOCATION SKU POOL_SIZE GEOGRAPHY POOL_IMAGE BLUEPRINT BLUEPRINT_OID WEB WEB_OID AGENT_IDENTITY AGENT_USER POOL PRESENTERS PRESENTER_IDS)
STATE_FILE=""
save_state() {
  [[ -n "$STATE_FILE" ]] || return 0
  local k; umask 077
  { for k in "${STATE_KEYS[@]}"; do printf '%s=%q\n' "$k" "${!k:-}"; done; } > "$STATE_FILE"
}
load_state() {
  mkdir -p "$STATE_DIR"; chmod 700 "$STATE_DIR"; STATE_FILE="$STATE_DIR/$RG.env"
  if [[ ! -f "$STATE_FILE" && -f "$LEGACY_STATE_DIR/$RG.env" ]]; then
    cp "$LEGACY_STATE_DIR/$RG.env" "$STATE_FILE"; chmod 600 "$STATE_FILE"; info "Moved saved answers from $LEGACY_STATE_DIR/$RG.env"
  fi
  # shellcheck source=/dev/null
  if [[ -f "$STATE_FILE" ]]; then source "$STATE_FILE"; info "Resuming with saved answers from $STATE_FILE"; fi
  save_state
}

deploy() { # deploy <deployApp true|false>
  local args=(image="$IMAGE" registryName="${ACR:-}" organizationName="$ORG" prefix="$PREFIX" deployApp="$1")
  if [[ "$1" == true ]]; then
    args+=(blueprintClientId="$BLUEPRINT" webClientId="$WEB" agentIdentityId="$AGENT_IDENTITY" agentUserId="$AGENT_USER"
           sessionPoolId="${POOL/#none/}" presenterObjectIds="$PRESENTER_IDS")
  fi
  az deployment group create -g "$RG" -n studio -f "$TEMPLATE" -p "${args[@]}" -o none --only-show-errors \
    || fail "The Azure deployment failed. Fix the error above and run this script again; finished steps are skipped."
}
# Agent Harness's first Azure layout reached its file share with the storage key over the public endpoint, which tenant
# policies often switch off. The current layout (private endpoint + managed identity) needs a new Container Apps
# environment, because a network cannot be added to an existing one.
move_old_layout() {
  [[ "${LAYOUT:-}" == vnet1 ]] && return 0
  local old e
  old="$(az containerapp env list -g "$RG" --query "[?starts_with(name, '$PREFIX-env-') && properties.vnetConfiguration.infrastructureSubnetId == null && properties.provisioningState != 'ScheduledForDelete'].name" -o tsv 2>/dev/null || true)"
  [[ -n "$old" ]] || return 0
  info "Agent Harness now keeps its file share private (no storage key, no public access). That needs a new"
  info "Container Apps environment, so the old one and the Agent Harness app in it are removed. Saved data, the agent,"
  info "sign-in app and pool stay; Agent Harness gets a new URL and the sign-in app is updated for it."
  confirm "Replace the environment now?" || fail "Stopped. Run again when ready."
  if az containerapp show -g "$RG" -n "$PREFIX-app" -o none 2>/dev/null; then
    info "Removing the old Agent Harness app (about a minute)..."
    az containerapp delete -g "$RG" -n "$PREFIX-app" -y -o none --only-show-errors || fail "Could not remove the old Agent Harness app."
  fi
  for e in $old; do
    info "Removing environment $e in the background."
    az containerapp env delete -g "$RG" -n "$e" -y --no-wait -o none --only-show-errors || true
  done
  STUDIO_URL=""; save_state
}
# An environment left in 'Failed' by an earlier attempt is removed so the next deployment creates it cleanly.
remove_failed_environment() {
  local e
  for e in $(az containerapp env list -g "$RG" --query "[?starts_with(name, '$PREFIX-cae-') && properties.provisioningState == 'Failed'].name" -o tsv 2>/dev/null); do
    info "Removing environment $e, left failed by the last attempt (a few minutes)..."
    az containerapp env delete -g "$RG" -n "$e" -y -o none --only-show-errors || fail "Could not remove $e."
  done
}
output() { az deployment group show -g "$RG" -n studio --query "properties.outputs.$1.value" -o tsv; }

ensure_registry() {
  ask ACR "Container registry name (global, lowercase)" "mauvtekstudio$RANDOM$RANDOM" is_acr
  if ! az acr show -g "$RG" -n "$ACR" -o none 2>/dev/null; then
    [[ "$(az acr check-name -n "$ACR" --query nameAvailable -o tsv)" == true ]] || { ACR=""; save_state; fail "That registry name is taken. Run again and pick another."; }
    az acr create -g "$RG" -n "$ACR" --sku Basic --admin-enabled false -o none --only-show-errors; info "Created registry $ACR."
  else info "Registry $ACR exists."; fi
}
build_image() {
  ensure_registry
  local tag context="$REPO_ROOT" export=""
  tag="$(git -C "$REPO_ROOT" rev-parse --short HEAD 2>/dev/null || echo local)-$(date +%H%M%S)"
  # Build from a clean export of the committed files, not the working tree (local edits or CRLF copies).
  # mktemp makes a 0700 directory, and the registry upload carries that into the image as 0600 files; open it up.
  if export="$(mktemp -d)" && chmod 755 "$export" && git -C "$REPO_ROOT" archive --format=tar HEAD 2>/dev/null | tar -xf - -C "$export" \
     && [[ -f "$export/Dockerfile" ]]; then context="$export"; fi
  info "Building the Agent Harness image in Azure (about 3 minutes)..."
  if ! az acr build -r "$ACR" -t "studio:$tag" --no-logs -o none --only-show-errors "$context"; then
    [[ -n "$export" ]] && rm -rf "$export"
    fail "The image build failed. Run: az acr task list-runs -r $ACR --top 1, then az acr task logs -r $ACR --run-id <id>"
  fi
  [[ -n "$export" ]] && rm -rf "$export"
  IMAGE="$ACR.azurecr.io/studio:$tag"; save_state; info "Image: $IMAGE"
}

PUBLISHED_REPO="mauvlans/agent-harness-for-windows-365"
resolve_published() { # pin the newest published build by digest, so every deploy is exact and repeatable
  local token digest
  token="$(curl -fsS "https://ghcr.io/token?scope=repository:$PUBLISHED_REPO:pull" | python3 -c 'import json,sys; print(json.load(sys.stdin)["token"])' 2>/dev/null)" \
    || return 1
  digest="$(curl -fsSI -H "Authorization: Bearer $token" \
    -H 'Accept: application/vnd.oci.image.index.v1+json, application/vnd.oci.image.manifest.v1+json, application/vnd.docker.distribution.manifest.v2+json' \
    "https://ghcr.io/v2/$PUBLISHED_REPO/manifests/main" | tr -d '\r' | awk -F': ' 'tolower($1)=="docker-content-digest" {print $2}')"
  [[ "$digest" == sha256:* ]] || return 1
  IMAGE="ghcr.io/$PUBLISHED_REPO@$digest"; save_state; info "Image: $IMAGE"
}
new_image() {
  if [[ "$IMAGE_SOURCE" == published ]]; then
    resolve_published && return 0
    info "The published image ghcr.io/$PUBLISHED_REPO can't be read (it may not be public yet)."
    confirm "Build the image in your own registry instead (about 3 minutes)?" || fail "No image to deploy."
    IMAGE_SOURCE=build; save_state
  fi
  build_image
}

wait_ready() {
  local code latest ready
  # The previous revision keeps answering until the new one is ready, so wait for the new revision first.
  for _ in $(seq 1 36); do
    latest="$(az containerapp show -g "$RG" -n "$PREFIX-app" --query properties.latestRevisionName -o tsv)"
    ready="$(az containerapp show -g "$RG" -n "$PREFIX-app" --query properties.latestReadyRevisionName -o tsv)"
    [[ -n "$latest" && "$latest" == "$ready" ]] && break
    sleep 10
  done
  [[ -n "$latest" && "$latest" == "$ready" ]] || fail "The new Agent Harness revision $latest did not start. Check: az containerapp logs show -g $RG -n $PREFIX-app --revision $latest --tail 50"
  for _ in $(seq 1 30); do
    code="$(curl -s -o /dev/null -w '%{http_code}' "$STUDIO_URL/api/health" || true)"
    [[ "$code" == 200 ]] && { info "Agent Harness is up: $STUDIO_URL"; return 0; }
    sleep 10
  done
  fail "Agent Harness did not answer within 5 minutes. Check: az containerapp logs show -g $RG -n $PREFIX-app --tail 50"
}


# ---- Tenant objects (Microsoft Graph) --------------------------------------------------------------------
# Directory objects use the Azure CLI sign-in. Cloud PC pools need CloudPC.ReadWrite.All, which the Azure CLI
# cannot request, so the pool uses one extra device-code sign-in (Microsoft Graph Command Line Tools).
GRAPH_ERR_FILE="$(mktemp)"; trap 'rm -f "$GRAPH_ERR_FILE"' EXIT
graph_err() { cat "$GRAPH_ERR_FILE" 2>/dev/null; }
enc() { python3 -c 'import sys, urllib.parse; print(urllib.parse.quote(sys.argv[1], safe=""))' "$1"; }
# graph METHOD PATH [JSON] [JMESPATH] — prints the (queried) result; returns 1 and keeps the error on failure.
graph() {
  local args=(rest -m "$1" -u "https://graph.microsoft.com$2" --only-show-errors) out
  [[ -n "${3:-}" ]] && args+=(-b "$3" --headers Content-Type=application/json)
  [[ -n "${4:-}" ]] && args+=(--query "$4" -o tsv) || args+=(-o json)
  if out="$(az "${args[@]}" 2>&1)"; then printf '%s' "$out"; return 0; fi
  printf '%s' "$out" > "$GRAPH_ERR_FILE"; return 1
}
# ensure LABEL FIND_FN CREATE_FN — each fn prints an ID; find first, create only when not found, re-check before retries.
ensure() {
  local label="$1" id _
  for _ in 1 2 3 4 5 6; do
    id="$($2 2>/dev/null || true)"; id="${id%%$'\n'*}"
    if [[ -n "$id" && "$id" != None ]]; then info "$label: ready."; ENSURED="$id"; return 0; fi
    id="$($3 2>/dev/null || true)"; id="${id%%$'\n'*}"
    if [[ -n "$id" && "$id" != None ]]; then info "$label: created."; ENSURED="$id"; return 0; fi
    sleep 10
  done
  fail "$label: could not be created. $(graph_err)"
}

# Presenters page: owners search people by name. The sign-in app reads basic profiles (name, email) with its own
# identity — Microsoft Graph application permission User.ReadBasic.All. Best-effort: Agent Harness works without it.
grant_people_search() {
  local web_sp graph_sp role=97235f07-e226-4f63-ace3-39588e11d3a1 n
  web_sp="$(graph GET "/v1.0/servicePrincipals?\$filter=$(enc "appId eq '$WEB'")" "" "value[0].id" || true)"
  graph_sp="$(graph GET "/v1.0/servicePrincipals?\$filter=$(enc "appId eq '00000003-0000-0000-c000-000000000000'")" "" "value[0].id" || true)"
  if [[ -z "$web_sp" || -z "$graph_sp" ]]; then info "People search for Presenters: skipped, cannot read the sign-in app. $(graph_err)"; return 0; fi
  n="$(graph GET "/v1.0/servicePrincipals/$web_sp/appRoleAssignments" "" "length(value[?appRoleId=='$role' && resourceId=='$graph_sp'])" || echo 0)"
  if [[ "$n" != 0 ]]; then info "People search for Presenters: ready."; return 0; fi
  if graph POST "/v1.0/servicePrincipals/$web_sp/appRoleAssignments" "{\"principalId\":\"$web_sp\",\"resourceId\":\"$graph_sp\",\"appRoleId\":\"$role\"}" >/dev/null; then
    info "People search for Presenters: granted (read basic user profiles)."
  else info "People search for Presenters: not granted ($(graph_err)). Agent Harness works; owners can add people after an admin grants it."; fi
}

CLOUDPC_TOKEN=""
cloudpc_token() {
  [[ -n "$CLOUDPC_TOKEN" ]] && return 0
  local client=14d82eec-204b-4c2f-b7e8-296a70dab67e login="https://login.microsoftonline.com/$TENANT/oauth2/v2.0" dc device interval expires start resp err
  dc="$(curl -fsS -X POST "$login/devicecode" -d "client_id=$client" --data-urlencode "scope=https://graph.microsoft.com/CloudPC.ReadWrite.All offline_access")" || fail "Could not start the Windows 365 sign-in."
  info "The Cloud PC pool needs one more Microsoft sign-in (Windows 365 permission the Azure CLI does not have):"
  printf '  \033[33m%s\033[0m\n' "$(python3 -c 'import json,sys; print(json.load(sys.stdin)["message"])' <<<"$dc")"
  device="$(python3 -c 'import json,sys; print(json.load(sys.stdin)["device_code"])' <<<"$dc")"
  interval="$(python3 -c 'import json,sys; print(json.load(sys.stdin).get("interval",5))' <<<"$dc")"
  expires="$(python3 -c 'import json,sys; print(json.load(sys.stdin)["expires_in"])' <<<"$dc")"; start=$SECONDS
  while (( SECONDS - start < expires )); do
    sleep "$interval"
    resp="$(curl -sS -X POST "$login/token" -d "grant_type=urn:ietf:params:oauth:grant-type:device_code" -d "client_id=$client" -d "device_code=$device")"
    CLOUDPC_TOKEN="$(python3 -c 'import json,sys; print(json.load(sys.stdin).get("access_token",""))' <<<"$resp")"
    [[ -n "$CLOUDPC_TOKEN" ]] && { info "Signed in."; return 0; }
    err="$(python3 -c 'import json,sys; print(json.load(sys.stdin).get("error",""))' <<<"$resp")"
    case "$err" in authorization_pending) ;; slow_down) interval=$((interval + 5)) ;; *) fail "The Windows 365 sign-in did not complete ($err). Run the script again." ;; esac
  done
  fail "The sign-in code expired. Run the script again."
}
# cloudpc METHOD PATH [JSON] [PYTHON-EXPR over d] — prints the expression result
cloudpc() {
  cloudpc_token
  local out args=(-sS -X "$1" "https://graph.microsoft.com$2" -H "Authorization: Bearer $CLOUDPC_TOKEN" -H "Content-Type: application/json" -w '\n%{http_code}')
  [[ -n "${3:-}" ]] && args+=(-d "$3")
  out="$(curl "${args[@]}" 2>&1)" || { printf '%s' "$out" > "$GRAPH_ERR_FILE"; return 1; }
  [[ "${out##*$'\n'}" == 2* ]] || { printf '%s' "${out%$'\n'*}" > "$GRAPH_ERR_FILE"; return 1; }
  out="${out%$'\n'*}"
  [[ -n "${4:-}" ]] && python3 -c "import json,sys; d=json.load(sys.stdin); r=($4); print(r if r is not None else '')" <<<"$out" || printf '%s' "$out"
}

setup_tenant_objects() {
  local me domains default_domain country sku_count i pick free names_bp names_agent names_web names_pool sponsor
  me="$(graph GET '/v1.0/me?$select=id' '' id)" || fail "Cannot read your account from Microsoft Graph. $(graph_err)"
  domains="$(graph GET /v1.0/domains '' "value[?isVerified].id")"
  default_domain="$(graph GET /v1.0/domains '' "value[?isDefault].id | [0]")"
  country="$(graph GET '/v1.0/organization?$select=countryLetterCode' '' "value[0].countryLetterCode" || true)"
  mapfile -t SKU_ROWS < <(graph GET /v1.0/subscribedSkus '' "value[?capabilityStatus=='Enabled'].[skuId, skuPartNumber, prepaidUnits.enabled, consumedUnits]" | awk -F'\t' '$3-$4>0')
  sku_count=${#SKU_ROWS[@]}; (( sku_count > 0 )) || fail "No licence with free seats was found for the agent user."

  info "These are created in your tenant (existing objects with the same names are reused):"
  is_name() { [[ "$1" =~ ^[A-Za-z0-9][A-Za-z0-9\ -]{0,29}$ ]] || { info "Use letters, numbers, spaces and dashes (max 30)."; return 1; }; }
  ask NAME "Name for Agent Harness objects" "Agent Harness" is_name
  is_upn() {
    [[ "$1" =~ ^[A-Za-z0-9._-]{1,64}@([A-Za-z0-9.-]+)$ ]] || { info "Use name@domain."; return 1; }
    grep -qixF "${BASH_REMATCH[1]}" <<<"$domains" || { info "Use a verified domain: $(tr '\n' ' ' <<<"$domains")"; return 1; }
  }
  ask AGENT_UPN "Agent user sign-in name" "studio-agent@$default_domain" is_upn
  is_country() { [[ "$1" =~ ^[A-Z]{2}$ ]] || { info "Two capital letters, for example US."; return 1; }; }
  ask USAGE_LOCATION "Agent user usage location (two letters)" "$country" is_country
  pick=1
  for i in "${!SKU_ROWS[@]}"; do
    IFS=$'\t' read -r _ part en used <<<"${SKU_ROWS[$i]}"; free=$((en - used))
    info "$(printf '%2d) %s  (%s free)' $((i + 1)) "$part" "$free")"
    [[ $pick == 1 && "$part" == *E7* ]] && pick=$((i + 1))
  done
  is_sku() { [[ "$1" =~ ^[0-9]+$ && "$1" -ge 1 && "$1" -le $sku_count ]] || is_guid "$1"; }
  ask SKU "Licence for the agent user (number from the list, needs Agent 365)" "${SKU:-$pick}" is_sku
  if [[ "$SKU" =~ ^[0-9]+$ ]]; then SKU="$(cut -f1 <<<"${SKU_ROWS[$((SKU - 1))]}")"; save_state; fi
  is_size() { [[ "$1" =~ ^[0-9]+$ && "$1" -le 50 ]] || { info "A number from 0 to 50."; return 1; }; }
  ask POOL_SIZE "Cloud PCs in the pool (0 = no pool yet)" "4" is_size
  is_geo() { [[ "$1" =~ ^[a-zA-Z]{2,40}$ ]] || { info "For example usWest, usCentral, usEast."; return 1; }; }
  (( POOL_SIZE > 0 )) && ask GEOGRAPHY "Cloud PC geography" "usWest" is_geo
  is_image() { [[ "$1" =~ ^(1|2|3|windows|office|dev)$ ]] || { info "Type 1, 2 or 3."; return 1; }; }
  if (( POOL_SIZE > 0 )); then
    info "Cloud PC image (Windows 11 Enterprise 25H2 gallery images):"
    info "   1) windows - Windows 11 only"
    info "   2) office  - Windows 11 + Microsoft 365 Apps (Word, Excel, PowerPoint, Outlook, Teams)"
    info "   3) dev     - Windows 11 Developer Configuration + Microsoft 365 Apps"
    ask POOL_IMAGE "Cloud PC image (number or name)" "office" is_image
    case "$POOL_IMAGE" in 1) POOL_IMAGE=windows ;; 2) POOL_IMAGE=office ;; 3) POOL_IMAGE=dev ;; esac; save_state
  fi
  local image_id="microsoftwindowsdesktop_windows-ent-cpc_win11-25h2-ent-cpc-m365"
  case "${POOL_IMAGE:-office}" in windows) image_id="microsoftwindowsdesktop_windows-ent-cpc_win11-25h2-ent-cpc" ;; dev) image_id="microsoftwindowsdesktop_windows-ent-cpc_win11-25h2-ent-cpc-devready" ;; esac

  names_bp="$NAME Blueprint"; names_agent="$NAME Agent"; names_web="$NAME Web"; names_pool="$NAME Pool"
  info ""
  info "Creating: '$names_bp', '$names_agent', agent user $AGENT_UPN (uses one licence), '$names_web'"
  (( POOL_SIZE > 0 )) && info "and '$names_pool' with $POOL_SIZE Cloud PCs in $GEOGRAPHY ($POOL_IMAGE image), billed through Copilot Credits while it exists."
  confirm "Continue?" || fail "Stopped before creating anything. Run again when ready."
  sponsor="[\"https://graph.microsoft.com/v1.0/users/$me\"]"

  find_bp() { if [[ -n "${BLUEPRINT_OID:-}" ]]; then graph GET "/v1.0/applications/$BLUEPRINT_OID" '' id; else graph GET "/v1.0/applications?\$filter=$(enc "displayName eq '$names_bp'")" '' "value[0].id"; fi; }
  make_bp() { graph POST /v1.0/applications/microsoft.graph.agentIdentityBlueprint "{\"@odata.type\":\"#microsoft.graph.agentIdentityBlueprint\",\"displayName\":\"$names_bp\",\"signInAudience\":\"AzureADMyOrg\",\"sponsors@odata.bind\":$sponsor,\"owners@odata.bind\":$sponsor}" id; }
  ensure "Agent blueprint" find_bp make_bp; BLUEPRINT_OID="$ENSURED"
  BLUEPRINT="$(graph GET "/v1.0/applications/$BLUEPRINT_OID" '' appId)"; save_state

  find_bpsp() { graph GET "/v1.0/servicePrincipals?\$filter=$(enc "appId eq '$BLUEPRINT'")" '' "value[0].id"; }
  make_bpsp() { graph POST /v1.0/servicePrincipals/microsoft.graph.agentIdentityBlueprintPrincipal "{\"appId\":\"$BLUEPRINT\"}" id; }
  ensure "Agent blueprint principal" find_bpsp make_bpsp; BLUEPRINT_SP="$ENSURED"

  find_agent() { if [[ -n "${AGENT_IDENTITY:-}" ]]; then graph GET "/v1.0/servicePrincipals/$AGENT_IDENTITY" '' id; else graph GET "/v1.0/servicePrincipals?\$filter=$(enc "displayName eq '$names_agent'")" '' "value[0].id"; fi; }
  make_agent() { graph POST /v1.0/servicePrincipals/microsoft.graph.agentIdentity "{\"displayName\":\"$names_agent\",\"agentIdentityBlueprintId\":\"$BLUEPRINT\",\"sponsors@odata.bind\":$sponsor}" id; }
  ensure "Agent identity" find_agent make_agent; AGENT_IDENTITY="$ENSURED"; save_state

  # What the agent may call: Agent 365 tools (MCP), MCP server metadata, Windows 365 computer use.
  local inherit="/v1.0/applications/$BLUEPRINT_OID/microsoft.graph.agentIdentityBlueprint/inheritablePermissions" row app want label rsp grant have missing
  for row in "da81128c-e5b5-4f9e-8d89-50d906f107c5|Tools.ListInvoke.All|Agent 365 tools" \
             "ea9ffc3e-8a23-4a7d-836d-234d7c7565c1|McpServersMetadata.Read.All|MCP server metadata" \
             "90ecec28-f5a6-42b3-9bde-dae1ca98f8b5|Computer.Get Computer.Do Computer.See Computer.Control|Windows 365 for Agents"; do
    IFS='|' read -r app want label <<<"$row"
    find_rsp() { graph GET "/v1.0/servicePrincipals?\$filter=$(enc "appId eq '$app'")" '' "value[0].id"; }
    make_rsp() { graph POST /v1.0/servicePrincipals "{\"appId\":\"$app\"}" id; }
    ensure "$label service" find_rsp make_rsp; rsp="$ENSURED"
    find_grant() { graph GET "/v1.0/oauth2PermissionGrants?\$filter=$(enc "clientId eq '$BLUEPRINT_SP'")" '' "value[?resourceId=='$rsp'].id | [0]"; }
    make_grant() { graph POST /v1.0/oauth2PermissionGrants "{\"clientId\":\"$BLUEPRINT_SP\",\"consentType\":\"AllPrincipals\",\"resourceId\":\"$rsp\",\"scope\":\"$want\"}" id; }
    ensure "$label consent" find_grant make_grant; grant="$ENSURED"
    have="$(graph GET "/v1.0/oauth2PermissionGrants/$grant" '' scope)"
    missing=""; for sc in $want; do [[ " $have " == *" $sc "* ]] || missing+=" $sc"; done
    if [[ -n "$missing" ]]; then
      graph PATCH "/v1.0/oauth2PermissionGrants/$grant" "{\"scope\":\"$(echo $have$missing)\"}" >/dev/null || fail "$label consent: could not add$missing. $(graph_err)"
    fi
    find_inh() { graph GET "$inherit" '' "value[?resourceAppId=='$app'].resourceAppId | [0]"; }
    make_inh() { graph POST "$inherit" "{\"resourceAppId\":\"$app\",\"inheritableScopes\":{\"@odata.type\":\"microsoft.graph.allAllowedScopes\"}}" resourceAppId; }
    ensure "$label inherited by the agent" find_inh make_inh
  done

  find_user() { if [[ -n "${AGENT_USER:-}" ]]; then graph GET "/v1.0/users/$AGENT_USER" '' id; else graph GET "/v1.0/users/$(enc "$AGENT_UPN")" '' id; fi; }
  make_user() { graph POST /v1.0/users/microsoft.graph.agentUser "{\"accountEnabled\":true,\"displayName\":\"$names_agent\",\"mailNickname\":\"${AGENT_UPN%@*}\",\"userPrincipalName\":\"$AGENT_UPN\",\"identityParentId\":\"$AGENT_IDENTITY\",\"usageLocation\":\"$USAGE_LOCATION\"}" id; }
  ensure "Agent user $AGENT_UPN" find_user make_user; AGENT_USER="$ENSURED"; save_state
  find_lic() { graph GET "/v1.0/users/$AGENT_USER/licenseDetails" '' "value[?skuId=='$SKU'].skuId | [0]"; }
  make_lic() { graph POST "/v1.0/users/$AGENT_USER/assignLicense" "{\"addLicenses\":[{\"skuId\":\"$SKU\",\"disabledPlans\":[]}],\"removeLicenses\":[]}" id; }
  ensure "Agent user licence" find_lic make_lic

  find_web() { if [[ -n "${WEB_OID:-}" ]]; then graph GET "/v1.0/applications/$WEB_OID" '' id; else graph GET "/v1.0/applications?\$filter=$(enc "displayName eq '$names_web'")" '' "value[0].id"; fi; }
  make_web() { graph POST /v1.0/applications "{\"displayName\":\"$names_web\",\"signInAudience\":\"AzureADMyOrg\",\"web\":{\"redirectUris\":[\"$STUDIO_URL/signin-oidc\"]}}" id; }
  ensure "Web sign-in app" find_web make_web; WEB_OID="$ENSURED"
  WEB="$(graph GET "/v1.0/applications/$WEB_OID" '' appId)"; save_state
  find_websp() { graph GET "/v1.0/servicePrincipals?\$filter=$(enc "appId eq '$WEB'")" '' "value[0].id"; }
  make_websp() { graph POST /v1.0/servicePrincipals "{\"appId\":\"$WEB\"}" id; }
  ensure "Web sign-in app principal" find_websp make_websp

  if (( POOL_SIZE == 0 )); then POOL=none; save_state; info "No pool yet: Agent Harness starts without Cloud PC sessions."; return 0; fi
  local pools=/beta/deviceManagement/virtualEndpoint/cloudPcPools
  find_pool() { cloudpc GET "$pools" '' "next((p['id'] for p in d['value'] if p['id']=='${POOL:-}' or p['displayName']=='$names_pool'), None)"; }
  make_pool() { cloudpc POST "$pools" "{\"@odata.type\":\"#microsoft.graph.cloudPcAgentPool\",\"displayName\":\"$names_pool\",\"description\":\"Agent Harness for Windows 365 ($RG)\",\"cloudPcConfiguration\":{\"imageId\":\"$image_id\",\"imageType\":\"gallery\",\"osLocale\":\"en-US\"},\"networkConfiguration\":{\"@odata.type\":\"#microsoft.graph.cloudPcMicrosoftHostedNetworkConfiguration\",\"geographicLocationType\":\"$GEOGRAPHY\",\"regionGroups\":[{\"regionGroup\":\"automatic\",\"regions\":[\"automatic\"]}]},\"capabilities\":{\"@odata.type\":\"#microsoft.graph.cloudPcAgentPoolCapabilityConfiguration\",\"enableSingleSignOn\":true},\"billingConfiguration\":{\"billingType\":\"copilotCredit\",\"billingPlanId\":\"00000000-0000-0000-0000-000000000000\"},\"scalingPolicy\":{\"minimumCount\":$POOL_SIZE,\"maximumCount\":$POOL_SIZE}}" "d['id']"; }
  cloudpc_token
  ensure "Cloud PC pool" find_pool make_pool; POOL="$ENSURED"; save_state
  local current
  current="$(cloudpc GET "$pools/$POOL" '' "d.get('cloudPcConfiguration', {}).get('imageId')" || true)"
  if [[ -n "$current" && "$current" != "$image_id" ]]; then
    if cloudpc PATCH "$pools/$POOL" "{\"@odata.type\":\"#microsoft.graph.cloudPcAgentPool\",\"cloudPcConfiguration\":{\"imageId\":\"$image_id\",\"imageType\":\"gallery\",\"osLocale\":\"en-US\"}}" >/dev/null; then
      info "Cloud PC pool image: changed to $image_id."
    else info "Cloud PC pool image: could not change it ($(graph_err)). Change it in Intune > Windows 365 > the pool's provisioning policy."; fi
  else info "Cloud PC pool image: $image_id."; fi
  find_asg() { cloudpc GET "$pools/$POOL/assignments" '' "next((a.get('id') or 'yes' for a in d['value'] if a.get('userPrincipalId')=='$AGENT_USER'), None)"; }
  make_asg() { cloudpc POST "$pools/$POOL/assignments" "{\"@odata.type\":\"#microsoft.graph.cloudPcAgentPoolUserAssignment\",\"userPrincipalId\":\"$AGENT_USER\"}" "d.get('id') or 'yes'"; }
  ensure "Pool assigned to the agent user" find_asg make_asg
  info "The pool provisions in the background (can take an hour). Agent Harness works meanwhile; sessions start once PCs are ready."
}
# ---------------------------------------------------------------------------------------------------------
bold "Agent Harness for Windows 365 — guided Azure install"
command -v az >/dev/null || fail "Install the Azure CLI first: https://learn.microsoft.com/cli/azure/install-azure-cli"
command -v curl >/dev/null || fail "curl is required."
az account show -o none 2>/dev/null || fail "Sign in first: az login"
[[ -f "$TEMPLATE" ]] || fail "Run this from a checkout of the agent-harness-for-windows-365 repository."

TENANT="$(az account show --query tenantId -o tsv)"
info "Signed in as $(az account show --query user.name -o tsv), tenant $TENANT"
info "Answers in [brackets] are defaults — press Enter to keep them."

bold "Where should Agent Harness live?"
# One earlier install on this machine: offer its resource group, so an update just needs Enter.
known_rgs="$(ls "$STATE_DIR"/*.env "$LEGACY_STATE_DIR"/*.env 2>/dev/null | xargs -r -n1 basename | sed 's/\.env$//' | sort -u)"
default_rg="rg-agent-harness"; [[ -n "$known_rgs" && "$(wc -l <<<"$known_rgs")" == 1 ]] && default_rg="$known_rgs"
RG="${RG:-}"; ask RG "Resource group (new or existing)" "$default_rg" is_rg
load_state
mapfile -t SUBS < <(az account list --query "[?tenantId=='$TENANT'].id" -o tsv)
if [[ -z "${SUBSCRIPTION:-}" ]]; then
  az account list --query "[?tenantId=='$TENANT'].[name,id]" -o tsv | nl -w2 -s') ' | sed 's/^/  /'
  SUBSCRIPTION="$(az account show --query id -o tsv)"
fi
is_sub() { [[ "$1" =~ ^[0-9]+$ && "$1" -ge 1 && "$1" -le "${#SUBS[@]}" ]] || is_guid "$1"; }
ask SUBSCRIPTION "Subscription (number from the list, or ID)" "$SUBSCRIPTION" is_sub
if [[ "$SUBSCRIPTION" =~ ^[0-9]+$ ]]; then SUBSCRIPTION="${SUBS[$((SUBSCRIPTION - 1))]}"; save_state; fi
az account set -s "$SUBSCRIPTION" || fail "Cannot use subscription $SUBSCRIPTION."
ask LOCATION "Azure region (needs Azure OpenAI gpt-6-luna)" "westus3" is_location
ask PREFIX "Short name for resources" "harness" is_prefix
ask ORG "Organization name shown in Agent Harness" "$(az account show --query tenantDisplayName -o tsv 2>/dev/null || echo Contoso)"

# New subscriptions often lack these resource providers; deployments fail until they are registered.
pending=()
for ns in Microsoft.App Microsoft.ContainerRegistry Microsoft.CognitiveServices Microsoft.Storage Microsoft.OperationalInsights Microsoft.ManagedIdentity Microsoft.Network; do
  if [[ "$(az provider show -n "$ns" --query registrationState -o tsv 2>/dev/null)" != Registered ]]; then
    info "Registering resource provider $ns (one time per subscription)..."
    az provider register -n "$ns" -o none || fail "Could not register $ns. Ask a subscription Owner or Contributor to run: az provider register -n $ns"
    pending+=("$ns")
  fi
done
for _ in $(seq 1 60); do
  [[ ${#pending[@]} -eq 0 ]] && break
  sleep 10; still=()
  for ns in "${pending[@]}"; do [[ "$(az provider show -n "$ns" --query registrationState -o tsv)" == Registered ]] || still+=("$ns"); done
  pending=("${still[@]}")
done
[[ ${#pending[@]} -eq 0 ]] || fail "Still registering: ${pending[*]}. Wait a few minutes and run this script again."
# Some subscriptions (Microsoft-internal ones, for example) refuse a VNet-integrated Container Apps environment
# until this Microsoft.Network feature is registered. Elsewhere it is not needed and may stay 'Pending' forever,
# so wait briefly and carry on either way.
FEATURE=AllowBringYourOwnPublicIpAddress
feature_state() { az feature show --namespace Microsoft.Network --name "$FEATURE" --query properties.state -o tsv 2>/dev/null; }
case "$(feature_state)" in
  Registered|Pending) ;;
  *)
    info "Registering subscription feature Microsoft.Network/$FEATURE (needed by some subscriptions for the network)..."
    if az feature register --namespace Microsoft.Network --name "$FEATURE" -o none --only-show-errors; then
      for _ in $(seq 1 12); do [[ "$(feature_state)" == Registered ]] && break; sleep 10; done
      [[ "$(feature_state)" == Registered ]] && { az provider register -n Microsoft.Network -o none || true; }
    fi ;;
esac

if [[ "$MODE" == update ]]; then
  [[ -n "${BLUEPRINT:-}" && -n "${STUDIO_URL:-}" ]] || fail "Nothing to update yet — run without --update first."
  [[ "${LAYOUT:-}" == vnet1 ]] || fail "Agent Harness's Azure layout changed (private file share). Run once without --update to move to it."
  bold "Update: newest image, then redeploy"
  info "Don't update while a Cloud PC session is running."
  confirm "Continue?" || exit 0
  grant_people_search
  new_image; deploy true; wait_ready
  bold "Updated."; exit 0
fi

# ---- Step 1: resource group, registry, image ------------------------------------------------------------
bold "Step 1 of 5 — resource group and Agent Harness image"
if [[ "$(az group exists -n "$RG")" != true ]]; then
  az group create -n "$RG" -l "$LOCATION" -o none --only-show-errors; info "Created resource group $RG."
else info "Resource group $RG exists."; fi
is_source() { [[ "$1" == published || "$1" == build ]] || { info "Type published or build."; return 1; }; }
info "Image: 'published' uses the ready-made Agent Harness image; 'build' builds it from this checkout in your own registry."
ask IMAGE_SOURCE "Image (published or build)" "published" is_source
if [[ "$IMAGE_SOURCE" == published ]]; then ACR=""; save_state; fi
if [[ -z "${IMAGE:-}" ]]; then new_image; else info "Image: $IMAGE (run with --update for a newer one)"; fi

# ---- Step 2: Azure resources and the Agent Harness URL ---------------------------------------------------------
bold "Step 2 of 5 — Azure resources (network, identity, storage, model, Container Apps environment)"
move_old_layout
remove_failed_environment
if [[ -z "${STUDIO_URL:-}" || -z "${MI_PRINCIPAL:-}" || "${LAYOUT:-}" != vnet1 ]]; then
  info "Deploying (about 5-10 minutes)..."
  deploy false
  STUDIO_URL="$(output studioUrl)"; MI_PRINCIPAL="$(output identityPrincipalId)"; LAYOUT="$(output layout)"; save_state
fi
info "Your Agent Harness URL: $STUDIO_URL"

# ---- Step 3: tenant objects from the installer ----------------------------------------------------------
bold "Step 3 of 5 — Agent Harness agent, sign-in app and Cloud PC pool in your tenant"
is_setup() { [[ "$1" == create || "$1" == existing ]] || { info "Type create or existing."; return 1; }; }
ask TENANT_SETUP "Create them now, or use ones you already have? (create or existing)" "create" is_setup
if [[ "$TENANT_SETUP" == existing ]]; then
  ask BLUEPRINT "Agent blueprint client ID" "" is_guid
  ask WEB "Web sign-in app client ID" "" is_guid
  ask AGENT_IDENTITY "Agent identity ID" "" is_guid
  ask AGENT_USER "Agent user ID" "" is_guid
  is_pool() { [[ "$1" == none ]] || is_guid "$1"; }
  ask POOL "Cloud PC pool ID (or 'none' to start without sessions)" "" is_pool
else
  setup_tenant_objects
fi
ask PRESENTERS "Who may start sessions? Emails or object IDs, comma-separated" "$(az ad signed-in-user show --query userPrincipalName -o tsv 2>/dev/null)" is_people
ids=()
for p in ${PRESENTERS//,/ }; do
  if [[ "$p" =~ $GUID_RE ]]; then ids+=("$p"); else
    oid="$(az ad user show --id "$p" --query id -o tsv 2>/dev/null)" || fail "Cannot find $p in this tenant."
    ids+=("$oid")
  fi
done
PRESENTER_IDS="[$(printf '"%s",' "${ids[@]}" | sed 's/,$//')]"; save_state

# The installer registers <origin>/signin-oidc; check it, because sign-in fails without it.
redirect="$STUDIO_URL/signin-oidc"
if ! grep -qxF "$redirect" <<<"$(az ad app show --id "$WEB" --query "web.redirectUris" -o tsv 2>/dev/null)"; then
  info "The web sign-in app does not list $redirect as a redirect URI."
  if confirm "Add it now?"; then
    web_oid="$(az ad app show --id "$WEB" --query id -o tsv)"
    uris="$(az ad app show --id "$WEB" --query "web.redirectUris" -o json | python3 -c 'import json,sys; u=json.load(sys.stdin); u.append(sys.argv[1]); print(json.dumps({"web":{"redirectUris":sorted(set(u))}}))' "$redirect")"
    az rest -m PATCH -u "https://graph.microsoft.com/v1.0/applications/$web_oid" -b "$uris" -o none || fail "Could not update the sign-in app."
    info "Added."
  else info "Sign-in will fail until you add it."; fi
fi

# ---- Step 4: trust the managed identity -----------------------------------------------------------------
bold "Step 4 of 5 — let Agent Harness's managed identity sign in as the agent and the sign-in app (no secrets)"
fic_name="mauvtek-studio-$(printf '%s' "$SUBSCRIPTION/$RG" | sha256sum | cut -c1-12)"
body="{\"name\":\"$fic_name\",\"issuer\":\"https://login.microsoftonline.com/$TENANT/v2.0\",\"subject\":\"$MI_PRINCIPAL\",\"audiences\":[\"api://AzureADTokenExchange\"]}"
add_fic() { # add_fic <label> <collection url>
  local n
  n="$(az rest -m GET -u "$2" --query "length(value[?subject=='$MI_PRINCIPAL'])" -o tsv 2>/dev/null)" \
    || fail "$1: cannot read it. Check the client ID and that you own the app or are an Application Administrator."
  if [[ "$n" != 0 ]]; then info "$1: already trusts this identity."; return; fi
  az rest -m POST -u "$2" -b "$body" -o none || fail "$1: could not add the federated credential (you need to own the app or be an Application Administrator)."
  info "$1: trust added."
}
add_fic "Agent blueprint" "https://graph.microsoft.com/beta/applications(appId='$BLUEPRINT')/microsoft.graph.agentIdentityBlueprint/federatedIdentityCredentials"
add_fic "Web sign-in app" "https://graph.microsoft.com/v1.0/applications(appId='$WEB')/federatedIdentityCredentials"
grant_people_search

# ---- Step 5: deploy Agent Harness ------------------------------------------------------------------------------
bold "Step 5 of 5 — deploy Agent Harness"
deploy true
wait_ready

bold "Done. Open $STUDIO_URL and sign in."
info "Check the agent and model connections from inside the container:"
info "  script -qec \"az containerapp exec -g $RG -n $PREFIX-app --command 'dotnet AgentHarness.dll --verify-upstreams'\" /dev/null"
info "Update later with:  bash infra/azure/deploy.sh --update"
info "Saved answers: $STATE_FILE"

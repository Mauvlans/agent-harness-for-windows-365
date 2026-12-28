<#
.SYNOPSIS
  Guided Azure install for Agent Harness for Windows 365 (README "Getting started: deploy on Azure"). Windows PowerShell 5.1 or PowerShell 7.

.EXAMPLE
  .\infra\azure\deploy.ps1            # guided install, or resume where you left off
  .\infra\azure\deploy.ps1 -Update    # move to the newest image and redeploy with your saved answers

.NOTES
  Needs the Azure CLI signed in with `az login` and this repository checked out.
  Answers are saved (no secrets) in ~\.agent-harness\<resource group>.json so you can stop and resume.
  If scripts are blocked: powershell -ExecutionPolicy Bypass -File .\infra\azure\deploy.ps1
#>
[CmdletBinding()]
param([switch]$Update)

$ErrorActionPreference = 'Stop'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$Template = Join-Path $RepoRoot 'infra/azure/studio.bicep'
$StateDir = Join-Path $HOME '.agent-harness'
$LegacyStateDir = Join-Path $HOME '.mauvtek-studio'   # answers saved before the rename to Agent Harness
$GuidRe = '^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$'
$PublishedRepo = 'mauvlans/agent-harness-for-windows-365'
$S = [ordered]@{}          # saved answers
$StateFile = $null

function Bold([string]$t) { Write-Host ''; Write-Host $t -ForegroundColor Cyan }
function Info([string]$t) { Write-Host "  $t" }
function Fail([string]$t) { Write-Host ''; Write-Host "Stopped: $t" -ForegroundColor Red; exit 1 }

function Save-State {
  if ($script:StateFile) { $S | ConvertTo-Json | Set-Content -Path $script:StateFile -Encoding UTF8 }
}
function Read-State([string]$rg) {
  if (-not (Test-Path $StateDir)) { New-Item -ItemType Directory -Path $StateDir | Out-Null }
  $script:StateFile = Join-Path $StateDir "$rg.json"
  $legacy = Join-Path $LegacyStateDir "$rg.json"
  if (-not (Test-Path $script:StateFile) -and (Test-Path $legacy)) { Copy-Item $legacy $script:StateFile; Info "Moved saved answers from $legacy" }
  if (Test-Path $script:StateFile) {
    $saved = Get-Content $script:StateFile -Raw | ConvertFrom-Json
    foreach ($p in $saved.PSObject.Properties) { $S[$p.Name] = [string]$p.Value }
    Info "Resuming with saved answers from $script:StateFile"
  }
  Save-State
}

# Ask "Key" "Question" "default" { validator returning $true/$false }  - a saved answer becomes the default.
function Ask([string]$key, [string]$question, [string]$default = '', [scriptblock]$check = $null) {
  if ($S.Contains($key) -and $S[$key]) { $default = $S[$key] }
  while ($true) {
    $prompt = if ($default) { "  $question [$default]" } else { "  $question" }
    $answer = Read-Host $prompt
    if ($null -eq $answer) { $answer = '' }
    $answer = $answer.Trim()
    if (-not $answer) { $answer = $default }
    if (-not $answer) { Info 'An answer is required.'; continue }
    if ($check -and -not (& $check $answer)) { continue }
    $S[$key] = $answer; Save-State; return $answer
  }
}
function Confirm-Step([string]$q) { $a = Read-Host "  $q [Y/n]"; return (-not $a) -or ($a -match '^[Yy]') }

function Test-Guid([string]$v) { if ($v -match $GuidRe) { return $true }; Info 'That is not an ID (expected xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx).'; return $false }

# Run az and return parsed JSON (or $null). Arguments never pass through a shell string.
# Run az and return parsed JSON (or $null). Arguments are passed as an array, never through a command string.
# Windows PowerShell 5.1 turns redirected native stderr into errors, so relax the preference around az.
function AzJson([string[]]$a, [switch]$Quiet) {
  $prev = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
  try {
    if ($Quiet) { $out = & az @a -o json --only-show-errors 2>$null } else { $out = & az @a -o json --only-show-errors }
    $code = $LASTEXITCODE
  } finally { $ErrorActionPreference = $prev }
  if ($code -ne 0) { return $null }
  $text = ($out | Out-String).Trim()
  if (-not $text) { return $null }
  # Windows PowerShell 5.1 emits a JSON array as ONE pipeline object; assign first so callers always get items.
  $obj = $text | ConvertFrom-Json
  return $obj
}
function AzRun([string[]]$a) {
  $prev = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
  try { & az @a -o none --only-show-errors; $code = $LASTEXITCODE } finally { $ErrorActionPreference = $prev }
  return ($code -eq 0)
}
function Write-JsonFile($obj) {
  $f = [IO.Path]::GetTempFileName()
  ($obj | ConvertTo-Json -Depth 10) | Set-Content -Path $f -Encoding ASCII
  return $f
}

function Deploy([bool]$app) {
  $p = [ordered]@{
    image = @{ value = $S.IMAGE }; registryName = @{ value = [string]$S.ACR }; organizationName = @{ value = $S.ORG }
    prefix = @{ value = $S.PREFIX }; deployApp = @{ value = $app }
  }
  if ($app) {
    $p.blueprintClientId = @{ value = $S.BLUEPRINT }; $p.webClientId = @{ value = $S.WEB }
    $p.agentIdentityId = @{ value = $S.AGENT_IDENTITY }; $p.agentUserId = @{ value = $S.AGENT_USER }
    $p.sessionPoolId = @{ value = $(if ($S.POOL -eq 'none') { '' } else { $S.POOL }) }
    $p.presenterObjectIds = @{ value = @($S.PRESENTER_IDS -split ',' | Where-Object { $_ }) }
  }
  $file = Write-JsonFile ([ordered]@{ '$schema' = 'https://schema.management.azure.com/schemas/2019-04-01/deploymentParameters.json#'; contentVersion = '1.0.0.0'; parameters = $p })
  try {
    if (-not (AzRun @('deployment', 'group', 'create', '-g', $S.RG, '-n', 'studio', '-f', $Template, '-p', "@$file"))) {
      Fail 'The Azure deployment failed. Fix the error above and run this script again; finished steps are skipped.'
    }
  } finally { Remove-Item $file -ErrorAction SilentlyContinue }
}
# Agent Harness's first Azure layout reached its file share with the storage key over the public endpoint, which tenant
# policies often switch off. The current layout (private endpoint + managed identity) needs a new Container Apps
# environment, because a network cannot be added to an existing one.
function Move-OldLayout {
  if ($S.LAYOUT -eq 'vnet1') { return }
  $old = @(AzJson @('containerapp', 'env', 'list', '-g', $S.RG) -Quiet | Where-Object { $_ -and $_.name -like "$($S.PREFIX)-env-*" -and -not $_.properties.vnetConfiguration.infrastructureSubnetId -and $_.properties.provisioningState -ne 'ScheduledForDelete' })
  if ($old.Count -eq 0) { return }
  Info 'Agent Harness now keeps its file share private (no storage key, no public access). That needs a new'
  Info 'Container Apps environment, so the old one and the Agent Harness app in it are removed. Saved data, the agent,'
  Info 'sign-in app and pool stay; Agent Harness gets a new URL and the sign-in app is updated for it.'
  if (-not (Confirm-Step 'Replace the environment now?')) { Fail 'Stopped. Run again when ready.' }
  if (AzJson @('containerapp', 'show', '-g', $S.RG, '-n', "$($S.PREFIX)-app") -Quiet) {
    Info 'Removing the old Agent Harness app (about a minute)...'
    if (-not (AzRun @('containerapp', 'delete', '-g', $S.RG, '-n', "$($S.PREFIX)-app", '-y'))) { Fail 'Could not remove the old Agent Harness app.' }
  }
  foreach ($e in $old) {
    Info "Removing environment $($e.name) in the background."
    AzRun @('containerapp', 'env', 'delete', '-g', $S.RG, '-n', $e.name, '-y', '--no-wait') | Out-Null
  }
  $S.STUDIO_URL = ''; Save-State
}
# An environment left in 'Failed' by an earlier attempt is removed so the next deployment creates it cleanly.
function Remove-FailedEnvironment {
  $failed = @(AzJson @('containerapp', 'env', 'list', '-g', $S.RG) -Quiet | Where-Object { $_ -and $_.name -like "$($S.PREFIX)-cae-*" -and $_.properties.provisioningState -eq 'Failed' })
  foreach ($e in $failed) {
    Info "Removing environment $($e.name), left failed by the last attempt (a few minutes)..."
    if (-not (AzRun @('containerapp', 'env', 'delete', '-g', $S.RG, '-n', $e.name, '-y'))) { Fail "Could not remove $($e.name)." }
  }
}

function Output([string]$name) { (AzJson @('deployment', 'group', 'show', '-g', $S.RG, '-n', 'studio')).properties.outputs.$name.value }

function Initialize-Registry {
  Ask 'ACR' 'Container registry name (global, lowercase)' ("mauvtekstudio{0}" -f (Get-Random -Minimum 10000000 -Maximum 99999999)) { param($v) if ($v -cmatch '^[a-z0-9]{5,50}$') { $true } else { Info 'Use 5-50 lowercase letters/numbers.'; $false } } | Out-Null
  if (-not (AzJson @('acr', 'show', '-g', $S.RG, '-n', $S.ACR) -Quiet)) {
    if (-not (AzJson @('acr', 'check-name', '-n', $S.ACR)).nameAvailable) { $S.ACR = ''; Save-State; Fail 'That registry name is taken. Run again and pick another.' }
    if (-not (AzRun @('acr', 'create', '-g', $S.RG, '-n', $S.ACR, '--sku', 'Basic', '--admin-enabled', 'false'))) { Fail 'Could not create the registry.' }
    Info "Created registry $($S.ACR)."
  } else { Info "Registry $($S.ACR) exists." }
}
function Build-Image {
  Initialize-Registry
  $sha = 'local'; $context = $RepoRoot; $export = $null
  if (Get-Command git -ErrorAction SilentlyContinue) {
    $prev = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
    try {
      $g = & git -C $RepoRoot rev-parse --short HEAD 2>$null; if ($LASTEXITCODE -eq 0 -and $g) { $sha = $g }
      # Build from a clean export of the committed files (LF endings per .gitattributes), not the working
      # tree: a Windows checkout may hold CRLF copies that fail the image's checksum step.
      $export = Join-Path ([IO.Path]::GetTempPath()) ("studio-build-" + [guid]::NewGuid().ToString('N'))
      New-Item -ItemType Directory -Path $export | Out-Null
      & git -C $RepoRoot archive --format=tar -o "$export.tar" HEAD 2>$null
      if ($LASTEXITCODE -eq 0) { & tar -xf "$export.tar" -C $export 2>$null }
      if ($LASTEXITCODE -eq 0 -and (Test-Path (Join-Path $export 'Dockerfile'))) { $context = $export }
    } finally { $ErrorActionPreference = $prev }
  }
  $tag = "$sha-$(Get-Date -Format HHmmss)"
  Info 'Building the Agent Harness image in Azure (about 3 minutes)...'
  try {
    if (-not (AzRun @('acr', 'build', '-r', $S.ACR, '-t', "studio:$tag", '--no-logs', $context))) { Fail "The image build failed. Run: az acr task list-runs -r $($S.ACR) --top 1, then az acr task logs -r $($S.ACR) --run-id <id>" }
  } finally {
    if ($export) { Remove-Item -Recurse -Force $export, "$export.tar" -ErrorAction SilentlyContinue }
  }
  $S.IMAGE = "$($S.ACR).azurecr.io/studio:$tag"; Save-State; Info "Image: $($S.IMAGE)"
}
function Resolve-Published { # pin the newest published build by digest, so every deploy is exact and repeatable
  try {
    $token = (Invoke-RestMethod "https://ghcr.io/token?scope=repository:${PublishedRepo}:pull").token
    $r = Invoke-WebRequest -UseBasicParsing -Method Head -Uri "https://ghcr.io/v2/$PublishedRepo/manifests/main" -Headers @{
      Authorization = "Bearer $token"
      Accept = 'application/vnd.oci.image.index.v1+json, application/vnd.oci.image.manifest.v1+json, application/vnd.docker.distribution.manifest.v2+json'
    }
    $digest = @($r.Headers['Docker-Content-Digest'])[0]
  } catch { $digest = $null }
  if (-not ($digest -like 'sha256:*')) { return $false }
  $S.IMAGE = "ghcr.io/$PublishedRepo@$digest"; Save-State; Info "Image: $($S.IMAGE)"; return $true
}
function New-Image {
  if ($S.IMAGE_SOURCE -eq 'published') {
    if (Resolve-Published) { return }
    Info "The published image ghcr.io/$PublishedRepo can't be read (it may not be public yet)."
    if (-not (Confirm-Step 'Build the image in your own registry instead (about 3 minutes)?')) { Fail 'No image to deploy.' }
    $S.IMAGE_SOURCE = 'build'; Save-State
  }
  Build-Image
}

function Wait-Ready {
  # The previous revision keeps answering until the new one is ready, so wait for the new revision first.
  $latest = $null; $ready = $null
  for ($i = 0; $i -lt 36; $i++) {
    $app = AzJson @('containerapp', 'show', '-g', $S.RG, '-n', "$($S.PREFIX)-app") -Quiet
    $latest = $app.properties.latestRevisionName; $ready = $app.properties.latestReadyRevisionName
    if ($latest -and $latest -eq $ready) { break }
    Start-Sleep -Seconds 10
  }
  if (-not $latest -or $latest -ne $ready) { Fail "The new Agent Harness revision $latest did not start. Check: az containerapp logs show -g $($S.RG) -n $($S.PREFIX)-app --revision $latest --tail 50" }
  for ($i = 0; $i -lt 30; $i++) {
    try { $r = Invoke-WebRequest -UseBasicParsing -Uri "$($S.STUDIO_URL)/api/health" -TimeoutSec 10; if ($r.StatusCode -eq 200) { Info "Agent Harness is up: $($S.STUDIO_URL)"; return } } catch { }
    Start-Sleep -Seconds 10
  }
  Fail "Agent Harness did not answer within 5 minutes. Check: az containerapp logs show -g $($S.RG) -n $($S.PREFIX)-app --tail 50"
}


# ---- Tenant objects (Microsoft Graph) ----------------------------------------------------------------------
# Directory objects use the Azure CLI sign-in. Cloud PC pools need CloudPC.ReadWrite.All, which the Azure CLI
# cannot request, so the pool uses one extra device-code sign-in (Microsoft Graph Command Line Tools).
$script:GraphError = ''
function Enc([string]$v) { [uri]::EscapeDataString($v) }
function Graph([string]$method, [string]$path, $body = $null) {
  $a = @('rest', '-m', $method, '-u', "https://graph.microsoft.com$path", '-o', 'json', '--only-show-errors')
  $file = $null
  if ($null -ne $body) { $file = Write-JsonFile $body; $a += @('-b', "@$file", '--headers', 'Content-Type=application/json') }
  $prev = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
  try { $raw = & az @a 2>&1; $code = $LASTEXITCODE }
  finally { $ErrorActionPreference = $prev; if ($file) { Remove-Item $file -ErrorAction SilentlyContinue } }
  if ($code -ne 0) { $script:GraphError = (@($raw | ForEach-Object { "$_" }) -join ' ').Trim(); return $null }
  $text = (@($raw | Where-Object { $_ -isnot [System.Management.Automation.ErrorRecord] }) | Out-String).Trim()
  if (-not $text) { return [pscustomobject]@{ ok = $true } }
  $obj = $text | ConvertFrom-Json
  return $obj
}
function First($list) { foreach ($i in @($list)) { if ($null -ne $i) { return $i } }; return $null }
# Find first; create only when not found; re-check before every retry so a lost response never duplicates.
function Ensure([string]$label, [scriptblock]$find, [scriptblock]$create) {
  for ($i = 1; $i -le 6; $i++) {
    $found = First (& $find)
    if ($found) { Info "${label}: ready."; return $found }
    $made = & $create
    if ($made) { Info "${label}: created."; return $made }
    if ($i -lt 6) { Start-Sleep -Seconds 10 }
  }
  Fail "${label}: could not be created. $script:GraphError"
}

$script:CloudPcToken = $null
function Get-CloudPcToken {
  if ($script:CloudPcToken) { return $script:CloudPcToken }
  $client = '14d82eec-204b-4c2f-b7e8-296a70dab67e'
  $login = "https://login.microsoftonline.com/$Tenant/oauth2/v2.0"
  $dc = Invoke-RestMethod -Method Post -Uri "$login/devicecode" -Body @{ client_id = $client; scope = 'https://graph.microsoft.com/CloudPC.ReadWrite.All offline_access' }
  Info 'The Cloud PC pool needs one more Microsoft sign-in (Windows 365 permission the Azure CLI does not have):'
  Write-Host "  $($dc.message)" -ForegroundColor Yellow
  $deadline = (Get-Date).AddSeconds([int]$dc.expires_in); $interval = [int]$dc.interval
  while ((Get-Date) -lt $deadline) {
    Start-Sleep -Seconds $interval
    try {
      $t = Invoke-RestMethod -Method Post -Uri "$login/token" -Body @{ grant_type = 'urn:ietf:params:oauth:grant-type:device_code'; client_id = $client; device_code = $dc.device_code }
      $script:CloudPcToken = $t.access_token; Info 'Signed in.'; return $script:CloudPcToken
    } catch {
      $e = $null; try { $e = ($_.ErrorDetails.Message | ConvertFrom-Json).error } catch { }
      if ($e -eq 'authorization_pending') { continue }
      if ($e -eq 'slow_down') { $interval += 5; continue }
      Fail "The Windows 365 sign-in did not complete ($e). Run the script again."
    }
  }
  Fail 'The sign-in code expired. Run the script again.'
}
function CloudPc([string]$method, [string]$path, $body = $null) {
  $h = @{ Authorization = "Bearer $(Get-CloudPcToken)" }
  try {
    if ($null -ne $body) { $r = Invoke-RestMethod -Method $method -Uri "https://graph.microsoft.com$path" -Headers $h -ContentType 'application/json' -Body ($body | ConvertTo-Json -Depth 10) }
    else { $r = Invoke-RestMethod -Method $method -Uri "https://graph.microsoft.com$path" -Headers $h }
    if ($null -eq $r -or ($r -is [string] -and $r.Length -eq 0)) { return [pscustomobject]@{ ok = $true } } # 204 No Content
    return $r
  } catch { $script:GraphError = "$($_.ErrorDetails.Message)"; return $null }
}

function Initialize-TenantObjects {
  $me = Graph GET '/v1.0/me?$select=id,userPrincipalName'
  if (-not $me) { Fail "Cannot read your account from Microsoft Graph. $script:GraphError" }
  $domains = @((Graph GET '/v1.0/domains').value | Where-Object { $_.isVerified })
  $defaultDomain = (First ($domains | Where-Object { $_.isDefault })).id
  $org = First (Graph GET '/v1.0/organization?$select=countryLetterCode').value
  $skus = @((Graph GET '/v1.0/subscribedSkus').value | Where-Object { $_.capabilityStatus -eq 'Enabled' -and ($_.prepaidUnits.enabled - $_.consumedUnits) -gt 0 })
  if ($skus.Count -eq 0) { Fail 'No licence with free seats was found for the agent user.' }

  Info 'These are created in your tenant (existing objects with the same names are reused):'
  Ask 'NAME' 'Name for Agent Harness objects' 'Agent Harness' { param($v) if ($v -match '^[A-Za-z0-9][A-Za-z0-9 -]{0,29}$') { $true } else { Info 'Use letters, numbers, spaces and dashes (max 30).'; $false } } | Out-Null
  $domainNames = @($domains | ForEach-Object { $_.id })
  Ask 'AGENT_UPN' 'Agent user sign-in name' "studio-agent@$defaultDomain" { param($v)
    if ($v -notmatch '^[A-Za-z0-9._-]{1,64}@([A-Za-z0-9.-]+)$') { Info 'Use name@domain.'; return $false }
    if ($domainNames -notcontains $Matches[1]) { Info "Use a verified domain: $($domainNames -join ', ')"; return $false }; $true } | Out-Null
  Ask 'USAGE_LOCATION' 'Agent user usage location (two letters)' "$($org.countryLetterCode)" { param($v) if ($v -cmatch '^[A-Z]{2}$') { $true } else { Info 'Two capital letters, for example US.'; $false } } | Out-Null
  for ($i = 0; $i -lt $skus.Count; $i++) { Info ("{0,2}) {1}  ({2} free)" -f ($i + 1), $skus[$i].skuPartNumber, ($skus[$i].prepaidUnits.enabled - $skus[$i].consumedUnits)) }
  $pick = 0; for ($i = 0; $i -lt $skus.Count; $i++) { if ($skus[$i].skuPartNumber -match 'E7') { $pick = $i; break } }
  $defaultSku = if ($S.SKU) { $S.SKU } else { "$($pick + 1)" }
  $sku = Ask 'SKU' 'Licence for the agent user (number from the list, needs Agent 365)' $defaultSku { param($v) ($v -match '^\d+$' -and [int]$v -ge 1 -and [int]$v -le $skus.Count) -or (Test-Guid $v) }
  if ($sku -match '^\d+$') { $S.SKU = $skus[[int]$sku - 1].skuId; Save-State }
  Ask 'POOL_SIZE' 'Cloud PCs in the pool (0 = no pool yet)' '4' { param($v) if ($v -match '^\d+$' -and [int]$v -le 50) { $true } else { Info 'A number from 0 to 50.'; $false } } | Out-Null
  if ([int]$S.POOL_SIZE -gt 0) {
    Ask 'GEOGRAPHY' 'Cloud PC geography' 'usWest' { param($v) if ($v -match '^[a-zA-Z]{2,40}$') { $true } else { Info 'For example usWest, usCentral, usEast.'; $false } } | Out-Null
    Info 'Cloud PC image (Windows 11 Enterprise 25H2 gallery images):'
    Info '   1) windows - Windows 11 only'
    Info '   2) office  - Windows 11 + Microsoft 365 Apps (Word, Excel, PowerPoint, Outlook, Teams)'
    Info '   3) dev     - Windows 11 Developer Configuration + Microsoft 365 Apps'
    $pick = Ask 'POOL_IMAGE' 'Cloud PC image (number or name)' 'office' { param($v) if ($v -in @('1', '2', '3', 'windows', 'office', 'dev')) { $true } else { Info 'Type 1, 2 or 3.'; $false } }
    $S.POOL_IMAGE = @{ '1' = 'windows'; '2' = 'office'; '3' = 'dev' }[$pick]; if (-not $S.POOL_IMAGE) { $S.POOL_IMAGE = $pick }; Save-State
  }
  $imageId = @{ windows = 'microsoftwindowsdesktop_windows-ent-cpc_win11-25h2-ent-cpc'; office = 'microsoftwindowsdesktop_windows-ent-cpc_win11-25h2-ent-cpc-m365'; dev = 'microsoftwindowsdesktop_windows-ent-cpc_win11-25h2-ent-cpc-devready' }[$(if ($S.POOL_IMAGE) { $S.POOL_IMAGE } else { 'office' })]

  $names = @{ bp = "$($S.NAME) Blueprint"; agent = "$($S.NAME) Agent"; web = "$($S.NAME) Web"; pool = "$($S.NAME) Pool" }
  Info ''
  Info "Creating: '$($names.bp)', '$($names.agent)', agent user $($S.AGENT_UPN) (uses one licence), '$($names.web)'"
  if ([int]$S.POOL_SIZE -gt 0) { Info "and '$($names.pool)' with $($S.POOL_SIZE) Cloud PCs in $($S.GEOGRAPHY) ($($S.POOL_IMAGE) image), billed through Copilot Credits while it exists." }
  if (-not (Confirm-Step 'Continue?')) { Fail 'Stopped before creating anything. Run again when ready.' }
  $sponsor = @("https://graph.microsoft.com/v1.0/users/$($me.id)")

  $bp = Ensure 'Agent blueprint' {
    if ($S.BLUEPRINT_OID) { Graph GET "/v1.0/applications/$($S.BLUEPRINT_OID)" }
    else { (Graph GET ("/v1.0/applications?`$filter=" + (Enc "displayName eq '$($names.bp)'"))).value }
  } { Graph POST '/v1.0/applications/microsoft.graph.agentIdentityBlueprint' ([ordered]@{
      '@odata.type' = '#microsoft.graph.agentIdentityBlueprint'; displayName = $names.bp; signInAudience = 'AzureADMyOrg'
      'sponsors@odata.bind' = $sponsor; 'owners@odata.bind' = $sponsor }) }
  $S.BLUEPRINT = $bp.appId; $S.BLUEPRINT_OID = $bp.id; Save-State

  $bpSp = Ensure 'Agent blueprint principal' { (Graph GET ("/v1.0/servicePrincipals?`$filter=" + (Enc "appId eq '$($S.BLUEPRINT)'"))).value } {
    Graph POST '/v1.0/servicePrincipals/microsoft.graph.agentIdentityBlueprintPrincipal' @{ appId = $S.BLUEPRINT } }

  $agent = Ensure 'Agent identity' {
    if ($S.AGENT_IDENTITY) { Graph GET "/v1.0/servicePrincipals/$($S.AGENT_IDENTITY)" }
    else { (Graph GET ("/v1.0/servicePrincipals?`$filter=" + (Enc "displayName eq '$($names.agent)'"))).value }
  } { Graph POST '/v1.0/servicePrincipals/microsoft.graph.agentIdentity' ([ordered]@{
      displayName = $names.agent; agentIdentityBlueprintId = $S.BLUEPRINT; 'sponsors@odata.bind' = $sponsor }) }
  $S.AGENT_IDENTITY = $agent.id; Save-State

  # What the agent may call: Agent 365 tools (MCP), MCP server metadata, Windows 365 computer use.
  $resources = @(
    @{ app = 'da81128c-e5b5-4f9e-8d89-50d906f107c5'; scopes = @('Tools.ListInvoke.All'); label = 'Agent 365 tools' },
    @{ app = 'ea9ffc3e-8a23-4a7d-836d-234d7c7565c1'; scopes = @('McpServersMetadata.Read.All'); label = 'MCP server metadata' },
    @{ app = '90ecec28-f5a6-42b3-9bde-dae1ca98f8b5'; scopes = @('Computer.Get', 'Computer.Do', 'Computer.See', 'Computer.Control'); label = 'Windows 365 for Agents' })
  $inherit = "/v1.0/applications/$($S.BLUEPRINT_OID)/microsoft.graph.agentIdentityBlueprint/inheritablePermissions"
  foreach ($r in $resources) {
    $rsp = Ensure "$($r.label) service" { (Graph GET ("/v1.0/servicePrincipals?`$filter=" + (Enc "appId eq '$($r.app)'"))).value } { Graph POST '/v1.0/servicePrincipals' @{ appId = $r.app } }
    $want = $r.scopes -join ' '
    $grant = Ensure "$($r.label) consent" {
      @((Graph GET ("/v1.0/oauth2PermissionGrants?`$filter=" + (Enc "clientId eq '$($bpSp.id)'"))).value | Where-Object { $_.resourceId -eq $rsp.id })
    } { Graph POST '/v1.0/oauth2PermissionGrants' ([ordered]@{ clientId = $bpSp.id; consentType = 'AllPrincipals'; resourceId = $rsp.id; scope = $want }) }
    $have = @("$($grant.scope)" -split ' ' | Where-Object { $_ })
    $missing = @($r.scopes | Where-Object { $have -notcontains $_ })
    if ($missing.Count -gt 0) {
      if (-not (Graph PATCH "/v1.0/oauth2PermissionGrants/$($grant.id)" @{ scope = (@($have + $missing) -join ' ') })) { Fail "$($r.label) consent: could not add $($missing -join ', '). $script:GraphError" }
    }
    Ensure "$($r.label) inherited by the agent" { @((Graph GET $inherit).value | Where-Object { $_.resourceAppId -eq $r.app }) } {
      Graph POST $inherit ([ordered]@{ resourceAppId = $r.app; inheritableScopes = @{ '@odata.type' = 'microsoft.graph.allAllowedScopes' } }) } | Out-Null
  }

  $user = Ensure "Agent user $($S.AGENT_UPN)" {
    if ($S.AGENT_USER) { Graph GET "/v1.0/users/$($S.AGENT_USER)" } else { Graph GET "/v1.0/users/$(Enc $S.AGENT_UPN)" }
  } { Graph POST '/v1.0/users/microsoft.graph.agentUser' ([ordered]@{
      accountEnabled = $true; displayName = $names.agent; mailNickname = $S.AGENT_UPN.Split('@')[0]; userPrincipalName = $S.AGENT_UPN
      identityParentId = $S.AGENT_IDENTITY; usageLocation = $S.USAGE_LOCATION }) }
  $S.AGENT_USER = $user.id; Save-State
  Ensure 'Agent user licence' { @((Graph GET "/v1.0/users/$($S.AGENT_USER)/licenseDetails").value | Where-Object { $_.skuId -eq $S.SKU }) } {
    Graph POST "/v1.0/users/$($S.AGENT_USER)/assignLicense" @{ addLicenses = @(@{ skuId = $S.SKU; disabledPlans = @() }); removeLicenses = @() } } | Out-Null

  $web = Ensure 'Web sign-in app' {
    if ($S.WEB_OID) { Graph GET "/v1.0/applications/$($S.WEB_OID)" }
    else { (Graph GET ("/v1.0/applications?`$filter=" + (Enc "displayName eq '$($names.web)'"))).value }
  } { Graph POST '/v1.0/applications' ([ordered]@{ displayName = $names.web; signInAudience = 'AzureADMyOrg'; web = @{ redirectUris = @("$($S.STUDIO_URL)/signin-oidc") } }) }
  $S.WEB = $web.appId; $S.WEB_OID = $web.id; Save-State
  Ensure 'Web sign-in app principal' { (Graph GET ("/v1.0/servicePrincipals?`$filter=" + (Enc "appId eq '$($S.WEB)'"))).value } { Graph POST '/v1.0/servicePrincipals' @{ appId = $S.WEB } } | Out-Null

  if ([int]$S.POOL_SIZE -eq 0) { $S.POOL = 'none'; Save-State; Info 'No pool yet: Agent Harness starts without Cloud PC sessions.'; return }
  $pool = Ensure 'Cloud PC pool' {
    @((CloudPc GET '/beta/deviceManagement/virtualEndpoint/cloudPcPools').value | Where-Object { ($S.POOL -and $_.id -eq $S.POOL) -or $_.displayName -eq $names.pool })
  } { CloudPc POST '/beta/deviceManagement/virtualEndpoint/cloudPcPools' ([ordered]@{
      '@odata.type' = '#microsoft.graph.cloudPcAgentPool'; displayName = $names.pool; description = "Agent Harness for Windows 365 ($($S.RG))"
      cloudPcConfiguration = @{ imageId = $imageId; imageType = 'gallery'; osLocale = 'en-US' }
      networkConfiguration = [ordered]@{ '@odata.type' = '#microsoft.graph.cloudPcMicrosoftHostedNetworkConfiguration'; geographicLocationType = $S.GEOGRAPHY; regionGroups = @(@{ regionGroup = 'automatic'; regions = @('automatic') }) }
      capabilities = [ordered]@{ '@odata.type' = '#microsoft.graph.cloudPcAgentPoolCapabilityConfiguration'; enableSingleSignOn = $true }
      billingConfiguration = @{ billingType = 'copilotCredit'; billingPlanId = '00000000-0000-0000-0000-000000000000' }
      scalingPolicy = @{ minimumCount = [int]$S.POOL_SIZE; maximumCount = [int]$S.POOL_SIZE } }) }
  $S.POOL = $pool.id; Save-State
  $current = (CloudPc GET "/beta/deviceManagement/virtualEndpoint/cloudPcPools/$($S.POOL)").cloudPcConfiguration.imageId
  if ($current -and $current -ne $imageId) {
    $patch = [ordered]@{ '@odata.type' = '#microsoft.graph.cloudPcAgentPool'; cloudPcConfiguration = @{ imageId = $imageId; imageType = 'gallery'; osLocale = 'en-US' } }
    if (CloudPc PATCH "/beta/deviceManagement/virtualEndpoint/cloudPcPools/$($S.POOL)" $patch) { Info "Cloud PC pool image: changed to $imageId." }
    else { Info "Cloud PC pool image: could not change it ($script:GraphError). Change it in Intune > Windows 365 > the pool's provisioning policy." }
  } else { Info "Cloud PC pool image: $imageId." }
  Ensure 'Pool assigned to the agent user' {
    @((CloudPc GET "/beta/deviceManagement/virtualEndpoint/cloudPcPools/$($S.POOL)/assignments").value | Where-Object { $_.userPrincipalId -eq $S.AGENT_USER })
  } { CloudPc POST "/beta/deviceManagement/virtualEndpoint/cloudPcPools/$($S.POOL)/assignments" @{ '@odata.type' = '#microsoft.graph.cloudPcAgentPoolUserAssignment'; userPrincipalId = $S.AGENT_USER } } | Out-Null
  Info 'The pool provisions in the background (can take an hour). Agent Harness works meanwhile; sessions start once PCs are ready.'
}

# Presenters page: owners search people by name. The sign-in app reads basic profiles (name, email) with its own
# identity - Microsoft Graph application permission User.ReadBasic.All. Best-effort: Agent Harness works without it.
function Grant-PeopleSearch {
  $webSp = First (Graph GET ("/v1.0/servicePrincipals?`$filter=" + (Enc "appId eq '$($S.WEB)'"))).value
  $graphSp = First (Graph GET ("/v1.0/servicePrincipals?`$filter=" + (Enc "appId eq '00000003-0000-0000-c000-000000000000'"))).value
  if (-not $webSp -or -not $graphSp) { Info "People search for Presenters: skipped, cannot read the sign-in app. $script:GraphError"; return }
  $role = '97235f07-e226-4f63-ace3-39588e11d3a1' # User.ReadBasic.All (application)
  $have = @((Graph GET "/v1.0/servicePrincipals/$($webSp.id)/appRoleAssignments").value | Where-Object { $_.appRoleId -eq $role -and $_.resourceId -eq $graphSp.id })
  if ($have.Count -gt 0) { Info 'People search for Presenters: ready.'; return }
  if (Graph POST "/v1.0/servicePrincipals/$($webSp.id)/appRoleAssignments" @{ principalId = $webSp.id; resourceId = $graphSp.id; appRoleId = $role }) { Info 'People search for Presenters: granted (read basic user profiles).' }
  else { Info "People search for Presenters: not granted ($script:GraphError). Agent Harness works; owners can add people after an admin grants it." }
}

# ---------------------------------------------------------------------------------------------------------
Bold 'Agent Harness for Windows 365 - guided Azure install'
if (-not (Get-Command az -ErrorAction SilentlyContinue)) { Fail 'Install the Azure CLI first: https://learn.microsoft.com/cli/azure/install-azure-cli' }
$account = AzJson @('account', 'show') -Quiet
if (-not $account) { Fail 'Sign in first: az login' }
if (-not (Test-Path $Template)) { Fail 'Run this from a checkout of the agent-harness-for-windows-365 repository.' }
$Tenant = $account.tenantId
Info "Signed in as $($account.user.name), tenant $Tenant"
Info 'Answers in [brackets] are defaults - press Enter to keep them.'

Bold 'Where should Agent Harness live?'
# One earlier install on this machine: offer its resource group, so an update just needs Enter.
$known = @(@($StateDir, $LegacyStateDir) | Where-Object { Test-Path $_ } | ForEach-Object { Get-ChildItem $_ -Filter '*.json' } | ForEach-Object { $_.BaseName } | Sort-Object -Unique)
$defaultRg = if ($known.Count -eq 1) { $known[0] } else { 'rg-agent-harness' }
$rg = Ask 'RG' 'Resource group (new or existing)' $defaultRg { param($v) if ($v -match '^[-_.()a-zA-Z0-9]{1,90}$') { $true } else { Info 'Use letters, numbers, - _ . ( ) only.'; $false } }
$S.Clear(); Read-State $rg; $S.RG = $rg; Save-State

$subs = @(AzJson @('account', 'list') | Where-Object { $_.tenantId -eq $Tenant })
if (-not $S.SUBSCRIPTION) {
  for ($i = 0; $i -lt $subs.Count; $i++) { Info ("{0,2}) {1}  {2}" -f ($i + 1), $subs[$i].name, $subs[$i].id) }
  $S.SUBSCRIPTION = $account.id
}
$sub = Ask 'SUBSCRIPTION' 'Subscription (number from the list, or ID)' $S.SUBSCRIPTION { param($v) if ($v -match '^\d+$' -and [int]$v -ge 1 -and [int]$v -le $subs.Count) { $true } else { Test-Guid $v } }
if ($sub -match '^\d+$') { $S.SUBSCRIPTION = $subs[[int]$sub - 1].id; Save-State }
if (-not (AzRun @('account', 'set', '-s', $S.SUBSCRIPTION))) { Fail "Cannot use subscription $($S.SUBSCRIPTION)." }
$locations = @(AzJson @('account', 'list-locations') | ForEach-Object { $_.name })
Ask 'LOCATION' 'Azure region (needs Azure OpenAI gpt-6-luna)' 'westus3' { param($v) if ($locations -contains $v) { $true } else { Info 'Unknown Azure region. Examples: westus3, centralus, eastus2.'; $false } } | Out-Null
Ask 'PREFIX' 'Short name for resources' 'harness' { param($v) if ($v -cmatch '^[a-z][a-z0-9]{2,11}$') { $true } else { Info 'Use 3-12 lowercase letters/numbers, starting with a letter.'; $false } } | Out-Null
$orgDefault = if ($account.tenantDisplayName) { $account.tenantDisplayName } else { 'Contoso' }
Ask 'ORG' 'Organization name shown in Agent Harness' $orgDefault | Out-Null

# New subscriptions often lack these resource providers; deployments fail until they are registered.
$providers = @('Microsoft.App', 'Microsoft.ContainerRegistry', 'Microsoft.CognitiveServices', 'Microsoft.Storage', 'Microsoft.OperationalInsights', 'Microsoft.ManagedIdentity', 'Microsoft.Network')
$pending = @()
foreach ($ns in $providers) {
  $state = (AzJson @('provider', 'show', '-n', $ns) -Quiet).registrationState
  if ($state -ne 'Registered') {
    Info "Registering resource provider $ns (one time per subscription)..."
    if (-not (AzRun @('provider', 'register', '-n', $ns))) { Fail "Could not register $ns. Ask a subscription Owner or Contributor to run: az provider register -n $ns" }
    $pending += $ns
  }
}
for ($i = 0; $pending.Count -gt 0 -and $i -lt 60; $i++) {
  Start-Sleep -Seconds 10
  $pending = @($pending | Where-Object { (AzJson @('provider', 'show', '-n', $_) -Quiet).registrationState -ne 'Registered' })
}
if ($pending.Count -gt 0) { Fail "Still registering: $($pending -join ', '). Wait a few minutes and run this script again." }
# Some subscriptions (Microsoft-internal ones, for example) refuse a VNet-integrated Container Apps environment
# until this Microsoft.Network feature is registered. Elsewhere it is not needed and may stay 'Pending' forever,
# so wait briefly and carry on either way.
$feature = 'AllowBringYourOwnPublicIpAddress'
if ((AzJson @('feature', 'show', '--namespace', 'Microsoft.Network', '--name', $feature) -Quiet).properties.state -notin @('Registered', 'Pending')) {
  Info "Registering subscription feature Microsoft.Network/$feature (needed by some subscriptions for the network)..."
  if (AzRun @('feature', 'register', '--namespace', 'Microsoft.Network', '--name', $feature)) {
    $state = ''
    for ($i = 0; $i -lt 12 -and $state -ne 'Registered'; $i++) {
      Start-Sleep -Seconds 10
      $state = (AzJson @('feature', 'show', '--namespace', 'Microsoft.Network', '--name', $feature) -Quiet).properties.state
    }
    if ($state -eq 'Registered') { AzRun @('provider', 'register', '-n', 'Microsoft.Network') | Out-Null } # propagate
  }
}

if ($Update) {
  if (-not $S.BLUEPRINT -or -not $S.STUDIO_URL) { Fail 'Nothing to update yet - run without -Update first.' }
  if ($S.LAYOUT -ne 'vnet1') { Fail "Agent Harness's Azure layout changed (private file share). Run once without -Update to move to it." }
  Bold 'Update: newest image, then redeploy'
  Info "Don't update while a Cloud PC session is running."
  if (-not (Confirm-Step 'Continue?')) { exit 0 }
  Grant-PeopleSearch
  New-Image; Deploy $true; Wait-Ready
  Bold 'Updated.'; exit 0
}

# ---- Step 1: resource group and image --------------------------------------------------------------------
Bold 'Step 1 of 5 - resource group and Agent Harness image'
if (-not (AzJson @('group', 'exists', '-n', $S.RG))) {
  if (-not (AzRun @('group', 'create', '-n', $S.RG, '-l', $S.LOCATION))) { Fail "Could not create resource group $($S.RG)." }
  Info "Created resource group $($S.RG)."
} else { Info "Resource group $($S.RG) exists." }
Info "Image: 'published' uses the ready-made Agent Harness image; 'build' builds it from this checkout in your own registry."
Ask 'IMAGE_SOURCE' 'Image (published or build)' 'published' { param($v) if ($v -in @('published', 'build')) { $true } else { Info 'Type published or build.'; $false } } | Out-Null
if ($S.IMAGE_SOURCE -eq 'published') { $S.ACR = ''; Save-State }
if (-not $S.IMAGE) { New-Image } else { Info "Image: $($S.IMAGE) (run with -Update for a newer one)" }

# ---- Step 2: Azure resources and the Agent Harness URL ----------------------------------------------------------
Bold 'Step 2 of 5 - Azure resources (network, identity, storage, model, Container Apps environment)'
Move-OldLayout
Remove-FailedEnvironment
if (-not $S.STUDIO_URL -or -not $S.MI_PRINCIPAL -or $S.LAYOUT -ne 'vnet1') {
  Info 'Deploying (about 5-10 minutes)...'
  Deploy $false
  $S.STUDIO_URL = Output 'studioUrl'; $S.MI_PRINCIPAL = Output 'identityPrincipalId'; $S.LAYOUT = Output 'layout'; Save-State
}
Info "Your Agent Harness URL: $($S.STUDIO_URL)"

# ---- Step 3: tenant objects from the installer -----------------------------------------------------------
Bold 'Step 3 of 5 - Agent Harness agent, sign-in app and Cloud PC pool in your tenant'
$tenantObjects = Ask 'TENANT_SETUP' "Create them now, or use ones you already have? (create or existing)" 'create' { param($v) if ($v -in @('create', 'existing')) { $true } else { Info 'Type create or existing.'; $false } }
if ($tenantObjects -eq 'existing') {
  $isGuid = { param($v) Test-Guid $v }
  Ask 'BLUEPRINT' 'Agent blueprint client ID' '' $isGuid | Out-Null
  Ask 'WEB' 'Web sign-in app client ID' '' $isGuid | Out-Null
  Ask 'AGENT_IDENTITY' 'Agent identity ID' '' $isGuid | Out-Null
  Ask 'AGENT_USER' 'Agent user ID' '' $isGuid | Out-Null
  Ask 'POOL' "Cloud PC pool ID (or 'none' to start without sessions)" '' { param($v) ($v -eq 'none') -or (Test-Guid $v) } | Out-Null
} else {
  Initialize-TenantObjects
}
$me = AzJson @('ad', 'signed-in-user', 'show') -Quiet
$people = Ask 'PRESENTERS' 'Who may start sessions? Emails or object IDs, comma-separated' $(if ($me) { $me.userPrincipalName } else { '' }) {
  param($v) foreach ($i in ($v -split ',' | ForEach-Object { $_.Trim() } | Where-Object { $_ })) { if (-not ($i -match $GuidRe -or $i -like '*@*')) { Info "'$i' is not an email address or object ID."; return $false } }; $true }
$ids = foreach ($p in ($people -split ',' | ForEach-Object { $_.Trim() } | Where-Object { $_ })) {
  if ($p -match $GuidRe) { $p } else { $u = AzJson @('ad', 'user', 'show', '--id', $p) -Quiet; if (-not $u) { Fail "Cannot find $p in this tenant." }; $u.id }
}
$S.PRESENTER_IDS = ($ids -join ','); Save-State

# The installer registers <origin>/signin-oidc; check it, because sign-in fails without it.
$redirect = "$($S.STUDIO_URL)/signin-oidc"
$webApp = AzJson @('ad', 'app', 'show', '--id', $S.WEB) -Quiet
if (-not $webApp) { Fail "Cannot read the web sign-in app $($S.WEB). Check the ID and your rights." }
$uris = @($webApp.web.redirectUris)
if ($uris -notcontains $redirect) {
  Info "The web sign-in app does not list $redirect as a redirect URI."
  if (Confirm-Step 'Add it now?') {
    $file = Write-JsonFile @{ web = @{ redirectUris = @($uris + $redirect | Sort-Object -Unique) } }
    try { if (-not (AzRun @('rest', '-m', 'PATCH', '-u', "https://graph.microsoft.com/v1.0/applications/$($webApp.id)", '-b', "@$file"))) { Fail 'Could not update the sign-in app.' } }
    finally { Remove-Item $file -ErrorAction SilentlyContinue }
    Info 'Added.'
  } else { Info 'Sign-in will fail until you add it.' }
}

# ---- Step 4: trust the managed identity ------------------------------------------------------------------
Bold "Step 4 of 5 - let Agent Harness's managed identity sign in as the agent and the sign-in app (no secrets)"
$sha = [Security.Cryptography.SHA256]::Create()
$hash = -join ($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes("$($S.SUBSCRIPTION)/$($S.RG)")) | ForEach-Object { $_.ToString('x2') })
$fic = @{ name = "mauvtek-studio-$($hash.Substring(0, 12))"; issuer = "https://login.microsoftonline.com/$Tenant/v2.0"; subject = $S.MI_PRINCIPAL; audiences = @('api://AzureADTokenExchange') }
# Object-ID paths only: the applications(appId='...') key form failed from Windows PowerShell (az.cmd).
function Resolve-AppObjectId([string]$appId, [string]$saved) {
  if ($saved) { return $saved }
  $r = Graph GET ("/v1.0/applications?`$select=id&`$filter=" + (Enc "appId eq '$appId'"))
  return (First $r.value).id
}
function Add-Fic([string]$label, [string]$path) {
  $existing = $null
  for ($i = 0; $i -lt 6 -and $null -eq $existing; $i++) {
    $existing = Graph GET $path
    if ($null -eq $existing) { Start-Sleep -Seconds 10 }
  }
  if ($null -eq $existing) { Fail "${label}: cannot read its federated credentials. $script:GraphError" }
  if (@($existing.value | Where-Object { $_.subject -eq $S.MI_PRINCIPAL }).Count -gt 0) { Info "${label}: already trusts this identity."; return }
  if (-not (Graph POST $path $fic)) { Fail "${label}: could not add the federated credential. $script:GraphError" }
  Info "${label}: trust added."
}
$S.BLUEPRINT_OID = Resolve-AppObjectId $S.BLUEPRINT $S.BLUEPRINT_OID
$S.WEB_OID = Resolve-AppObjectId $S.WEB $S.WEB_OID
if (-not $S.BLUEPRINT_OID) { Fail "Agent blueprint $($S.BLUEPRINT) was not found in this tenant. $script:GraphError" }
if (-not $S.WEB_OID) { Fail "Web sign-in app $($S.WEB) was not found in this tenant. $script:GraphError" }
Save-State
Add-Fic 'Agent blueprint' "/beta/applications/$($S.BLUEPRINT_OID)/microsoft.graph.agentIdentityBlueprint/federatedIdentityCredentials"
Add-Fic 'Web sign-in app' "/v1.0/applications/$($S.WEB_OID)/federatedIdentityCredentials"
Grant-PeopleSearch

# ---- Step 5: deploy Agent Harness -------------------------------------------------------------------------------
Bold 'Step 5 of 5 - deploy Agent Harness'
Deploy $true
Wait-Ready

Bold "Done. Open $($S.STUDIO_URL) and sign in."
Info 'Update later with:  .\infra\azure\deploy.ps1 -Update'
Info "Saved answers: $script:StateFile"

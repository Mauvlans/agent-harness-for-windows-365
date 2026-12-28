// Agent Harness for Windows 365 — Azure hosting (ADR 007). Resource-group scope.
// One container (never two: the session journal is single-writer), owner-only Azure Files state reached
// through a private endpoint and mounted with the managed identity (no storage key, no public storage
// access), a user-assigned managed identity instead of secrets, optional Azure OpenAI deployment.
// Entra objects (blueprint, agent identity/user, web sign-in app, federated credentials) are created by the
// installer through Microsoft Graph; this template only takes their IDs.

targetScope = 'resourceGroup'

@description('Azure region, e.g. westus2.')
param location string = resourceGroup().location

@description('Short lowercase prefix for resource names (3-12 chars).')
@minLength(3)
@maxLength(12)
param prefix string = 'harness'

@description('Container image pinned by digest, e.g. ghcr.io/mauvlans/agent-harness-for-windows-365@sha256:...')
param image string

@description('Public HTTPS origin users open, e.g. https://studio.contoso.com. Empty = the app\'s Azure address (https://<prefix>-app.<environment domain>). Must match the web sign-in app redirect URI.')
param publicBaseUrl string = ''

@description('Optional private Azure Container Registry in THIS resource group (name only). Empty = public image.')
param registryName string = ''

@description('Display name shown in Studio for the organization.')
param organizationName string

@description('false = phase 1: create the identity, storage, model and environment only and output the Studio URL for tenant setup. true = deploy Studio.')
param deployApp bool = true

// ---- Entra IDs created by the installer (required when deployApp = true) -----------------------------
param tenantId string = subscription().tenantId
param webClientId string = ''
param blueprintClientId string = ''
param agentIdentityId string = ''
param agentUserId string = ''
@description('Agent 365 Tools audience (MCP).')
param mcpAudience string = 'da81128c-e5b5-4f9e-8d89-50d906f107c5'
param agentDisplayName string = 'Studio Agent'
@description('Entra object IDs allowed to present (start sessions).')
param presenterObjectIds array = []
@description('Windows 365 for Agents pool ID; empty leaves session checkout off.')
param sessionPoolId string = ''

// ---- Model ------------------------------------------------------------------------------------------
@description('Create an Azure OpenAI account + deployment here. If false, set existingModelEndpoint and grant the identity yourself.')
param createModel bool = true
param modelName string = 'gpt-6-luna'
param modelVersion string = '2026-09-22'
@description('Thousands of tokens per minute for the GlobalStandard deployment.')
param modelCapacity int = 50
param existingModelEndpoint string = ''
param modelDeploymentName string = 'studio'

// ---- Network ----------------------------------------------------------------------------------------
@description('Address space for Studio\'s virtual network (a /16 is carved into the Container Apps and private-endpoint subnets). Change it only if it overlaps a network you peer with.')
param vnetAddressPrefix string = '10.240.0.0/16'
@description('Source range of the Container Apps platform ingress (Envoy) as seen by the container. Observed 2026-12-22: ::ffff:100.100.0.40; Microsoft reserves 100.100.0.0/17 and three /19s in 100.100.128.0/17 for the platform.')
param ingressTrustedNetwork string = '100.100.0.0/16'

var suffix = uniqueString(resourceGroup().id)
var tags = { app: 'mauvtek-agent-studio', adr: '007' }
var login = environment().authentication.loginEndpoint // e.g. https://login.microsoftonline.com/

resource identity 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' = {
  name: '${prefix}-id-${suffix}'
  location: location
  tags: tags
}

// ---- Network: Container Apps subnet + private endpoint subnet ------------------------------------------
resource vnet 'Microsoft.Network/virtualNetworks@2024-05-01' = {
  name: '${prefix}-vnet-${suffix}'
  location: location
  tags: tags
  properties: {
    addressSpace: { addressPrefixes: [ vnetAddressPrefix ] }
    subnets: [
      {
        name: 'apps'
        properties: {
          addressPrefix: cidrSubnet(vnetAddressPrefix, 23, 0)
          delegations: [ { name: 'apps', properties: { serviceName: 'Microsoft.App/environments' } } ]
        }
      }
      {
        name: 'endpoints'
        properties: { addressPrefix: cidrSubnet(vnetAddressPrefix, 28, 32) }
      }
    ]
  }
}

// Storage: no account key and no public endpoint (what tenant governance policies commonly enforce).
// Container Apps mounts the share over the private endpoint with the managed identity (SMB OAuth).
resource storage 'Microsoft.Storage/storageAccounts@2025-06-01' = {
  name: take('${prefix}st${suffix}', 24)
  location: location
  tags: tags
  sku: { name: 'Standard_LRS' }
  kind: 'StorageV2'
  properties: {
    minimumTlsVersion: 'TLS1_2'
    allowBlobPublicAccess: false
    supportsHttpsTrafficOnly: true
    allowSharedKeyAccess: false
    publicNetworkAccess: 'Disabled'
    networkAcls: { defaultAction: 'Deny', bypass: 'AzureServices' }
    azureFilesIdentityBasedAuthentication: { directoryServiceOptions: 'None', smbOAuthSettings: { isSmbOAuthEnabled: true } }
  }
}

resource filesDns 'Microsoft.Network/privateDnsZones@2024-06-01' = {
  name: 'privatelink.file.${environment().suffixes.storage}'
  location: 'global'
  tags: tags
}

resource filesDnsLink 'Microsoft.Network/privateDnsZones/virtualNetworkLinks@2024-06-01' = {
  parent: filesDns
  name: '${prefix}-vnet-link'
  location: 'global'
  properties: { registrationEnabled: false, virtualNetwork: { id: vnet.id } }
}

resource filesEndpoint 'Microsoft.Network/privateEndpoints@2024-05-01' = {
  name: '${prefix}-files-pe-${suffix}'
  location: location
  tags: tags
  properties: {
    subnet: { id: '${vnet.id}/subnets/endpoints' }
    privateLinkServiceConnections: [ { name: 'files', properties: { privateLinkServiceId: storage.id, groupIds: [ 'file' ] } } ]
  }
}

resource filesEndpointDns 'Microsoft.Network/privateEndpoints/privateDnsZoneGroups@2024-05-01' = {
  parent: filesEndpoint
  name: 'default'
  properties: { privateDnsZoneConfigs: [ { name: 'file', properties: { privateDnsZoneId: filesDns.id } } ] }
}

// Storage File Data SMB MI Admin: required for managed-identity SMB mounts (Azure Files checks the admin SID).
resource filesRole 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(storage.id, identity.id, 'a235d3ee-5935-4cfb-8cc5-a3303ad5995e')
  scope: storage
  properties: {
    principalId: identity.properties.principalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', 'a235d3ee-5935-4cfb-8cc5-a3303ad5995e')
  }
}

resource files 'Microsoft.Storage/storageAccounts/fileServices@2025-06-01' = {
  parent: storage
  name: 'default'
}

resource share 'Microsoft.Storage/storageAccounts/fileServices/shares@2025-06-01' = {
  parent: files
  name: 'studio-state'
  properties: { shareQuota: 10, enabledProtocols: 'SMB' }
}

resource logs 'Microsoft.OperationalInsights/workspaces@2023-09-01' = {
  name: '${prefix}-logs-${suffix}'
  location: location
  tags: tags
  properties: { sku: { name: 'PerGB2018' }, retentionInDays: 30 }
}

// A VNet setting cannot be added to an existing environment, so this layout uses a new name ('cae');
// the install scripts remove an older 'env' environment and its app before deploying this one.
resource env 'Microsoft.App/managedEnvironments@2026-03-02-preview' = {
  name: '${prefix}-cae-${suffix}'
  location: location
  tags: tags
  identity: { type: 'UserAssigned', userAssignedIdentities: { '${identity.id}': {} } }
  properties: {
    vnetConfiguration: { infrastructureSubnetId: '${vnet.id}/subnets/apps', internal: false }
    workloadProfiles: [ { name: 'Consumption', workloadProfileType: 'Consumption' } ]
    appLogsConfiguration: {
      destination: 'log-analytics'
      logAnalyticsConfiguration: { customerId: logs.properties.customerId, sharedKey: logs.listKeys().primarySharedKey }
    }
  }
}

resource envStorage 'Microsoft.App/managedEnvironments/storages@2026-03-02-preview' = {
  parent: env
  name: 'studiostate'
  dependsOn: [ filesRole, filesEndpointDns, filesDnsLink ]
  properties: {
    azureFile: {
      accountName: storage.name
      identity: identity.id // managed-identity SMB mount (no account key)
      shareName: share.name
      accessMode: 'ReadWrite'
    }
  }
}

resource openai 'Microsoft.CognitiveServices/accounts@2024-10-01' = if (createModel) {
  name: '${prefix}-oai-${suffix}'
  location: location
  tags: tags
  kind: 'OpenAI'
  sku: { name: 'S0' }
  properties: {
    customSubDomainName: '${prefix}-oai-${suffix}'
    publicNetworkAccess: 'Enabled'
    disableLocalAuth: true // Entra (managed identity) only; no API keys.
  }
}

resource deployment 'Microsoft.CognitiveServices/accounts/deployments@2024-10-01' = if (createModel) {
  parent: openai
  name: modelDeploymentName
  sku: { name: 'GlobalStandard', capacity: modelCapacity }
  properties: {
    model: union({ format: 'OpenAI', name: modelName }, empty(modelVersion) ? {} : { version: modelVersion })
  }
}

// Cognitive Services OpenAI User
resource modelRole 'Microsoft.Authorization/roleAssignments@2022-04-01' = if (createModel) {
  name: guid(openai.id, identity.id, '5e0bd9bd-7b93-4f28-af87-19fc36ad61bd')
  scope: openai
  properties: {
    principalId: identity.properties.principalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '5e0bd9bd-7b93-4f28-af87-19fc36ad61bd')
  }
}

resource registry 'Microsoft.ContainerRegistry/registries@2023-07-01' existing = if (!empty(registryName)) {
  name: empty(registryName) ? 'unused' : registryName
}

// AcrPull
resource pullRole 'Microsoft.Authorization/roleAssignments@2022-04-01' = if (!empty(registryName)) {
  name: guid(resourceGroup().id, registryName, identity.id, '7f951dda-4ed3-4680-a7ca-43fe172d538d')
  scope: registry
  properties: {
    principalId: identity.properties.principalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '7f951dda-4ed3-4680-a7ca-43fe172d538d')
  }
}

var modelEndpoint = createModel ? openai!.properties.endpoint : existingModelEndpoint
var stateRoot = '/var/lib/mauvtek-studio'
var appName = '${prefix}-app'
var origin = empty(publicBaseUrl) ? 'https://${appName}.${env.properties.defaultDomain}' : publicBaseUrl
var publicHost = split(split(origin, '://')[1], '/')[0]
var presenterEnv = [for (oid, i) in presenterObjectIds: { name: 'Frontend__AllowedPresenterOids__${i}', value: oid }]
var poolEnv = empty(sessionPoolId) ? [
  { name: 'Frontend__SessionCheckoutEnabled', value: 'false' }
] : [
  { name: 'Frontend__SessionCheckoutEnabled', value: 'true' }
  { name: 'Frontend__SessionPoolId', value: sessionPoolId }
]

resource app 'Microsoft.App/containerApps@2024-03-01' = if (deployApp) {
  name: appName
  location: location
  tags: tags
  identity: { type: 'UserAssigned', userAssignedIdentities: { '${identity.id}': {} } }
  dependsOn: [ envStorage, pullRole ]
  properties: {
    environmentId: env.id
    workloadProfileName: 'Consumption'
    configuration: {
      activeRevisionsMode: 'Single'
      ingress: { external: true, targetPort: 8080, transport: 'auto', allowInsecure: false }
      registries: empty(registryName) ? [] : [ { server: '${registryName}.azurecr.io', identity: identity.id } ]
    }
    template: {
      // Exactly one replica: the journal's exclusive lock refuses a second writer (ADR 007 evidence).
      scale: { minReplicas: 1, maxReplicas: 1 }
      volumes: [
        {
          name: 'state'
          storageType: 'AzureFile'
          storageName: 'studiostate'
          mountOptions: 'dir_mode=0700,file_mode=0600,uid=1654,gid=1654,mfsymlinks,cache=strict'
        }
      ]
      containers: [
        {
          name: 'studio'
          image: image
          resources: { cpu: json('1.0'), memory: '2Gi' }
          volumeMounts: [ { volumeName: 'state', mountPath: stateRoot } ]
          // TCP probes: Studio answers HTTP only to its HTTPS origin through the ingress network.
          probes: [
            { type: 'Startup', tcpSocket: { port: 8080 }, periodSeconds: 10, failureThreshold: 30 }
            { type: 'Liveness', tcpSocket: { port: 8080 }, periodSeconds: 30, failureThreshold: 3 }
          ]
          env: concat([
            { name: 'ASPNETCORE_ENVIRONMENT', value: 'Production' }
            { name: 'DOTNET_EnableDiagnostics', value: '0' }
            { name: 'StudioHosting__Mode', value: 'ingress' }
            { name: 'StudioHosting__BindAddress', value: '0.0.0.0' }
            { name: 'StudioHosting__Port', value: '8080' }
            { name: 'StudioHosting__TrustedNetworks__0', value: ingressTrustedNetwork }
            { name: 'AllowedHosts', value: publicHost }
            { name: 'StudioHosting__DataProtectionPath', value: '${stateRoot}/keys' }
            { name: 'Frontend__ChatEnabled', value: 'true' }
            { name: 'Frontend__ChatStatePath', value: '${stateRoot}/chat' }
            { name: 'Frontend__OrganizationName', value: organizationName }
            { name: 'Frontend__AgentDisplayName', value: agentDisplayName }
            { name: 'Frontend__AgentIdentityId', value: agentIdentityId }
            { name: 'Frontend__AgentUserId', value: agentUserId }
            { name: 'Frontend__McpAudience', value: mcpAudience }
            { name: 'TokenValidation__TenantId', value: tenantId }
            { name: 'Screenshare__PublicBaseUrl', value: origin }
            { name: 'Screenshare__AllowedTenantIds__0', value: tenantId }
            { name: 'Screenshare__AzureAd__Instance', value: login }
            { name: 'Screenshare__AzureAd__TenantId', value: tenantId }
            { name: 'Screenshare__AzureAd__ClientId', value: webClientId }
            { name: 'Screenshare__AzureAd__ClientCredentials__0__SourceType', value: 'SignedAssertionFromManagedIdentity' }
            { name: 'Screenshare__AzureAd__ClientCredentials__0__ManagedIdentityClientId', value: identity.properties.clientId }
            { name: 'Connections__ServiceConnection__Settings__AuthType', value: 'UserManagedIdentity' }
            { name: 'Connections__ServiceConnection__Settings__ClientId', value: blueprintClientId }
            { name: 'Connections__ServiceConnection__Settings__AgentId', value: blueprintClientId }
            { name: 'Connections__ServiceConnection__Settings__ManagedIdentityClientId', value: identity.properties.clientId }
            { name: 'Connections__ServiceConnection__Settings__AuthorityEndpoint', value: '${login}${tenantId}' }
            { name: 'AIServices__AzureOpenAI__AuthMode', value: 'ManagedIdentity' }
            { name: 'AIServices__AzureOpenAI__Endpoint', value: modelEndpoint }
            { name: 'AIServices__AzureOpenAI__DeploymentName', value: modelDeploymentName }
            { name: 'AZURE_CLIENT_ID', value: identity.properties.clientId }
            { name: 'AZURE_TENANT_ID', value: tenantId }
          ], presenterEnv, poolEnv)
        }
      ]
    }
  }
}

output studioUrl string = origin
output signInRedirectUri string = '${origin}/signin-oidc'
output customDomainVerificationId string = env.properties.customDomainConfiguration.customDomainVerificationId
output identityClientId string = identity.properties.clientId
output identityPrincipalId string = identity.properties.principalId
output modelEndpoint string = modelEndpoint
output trustedIngressNetwork string = ingressTrustedNetwork
output environmentName string = env.name
output layout string = 'vnet1'

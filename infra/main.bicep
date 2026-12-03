targetScope = 'resourceGroup'

@description('Short workload name used as the naming prefix.')
@minLength(2)
@maxLength(16)
param workloadName string = 'canopy'

@description('Deployment environment name (e.g. pilot, prod).')
@allowed([
  'dev'
  'pilot'
  'prod'
])
param environmentName string = 'pilot'

@description('Azure region for all resources.')
param location string = resourceGroup().location

@description('Azure Container Registry SKU.')
@allowed([
  'Basic'
  'Standard'
  'Premium'
])
param acrSkuName string = 'Basic'

@description('Enable Key Vault purge protection (recommended for production).')
param enableKeyVaultPurgeProtection bool = true

@description('Create placeholder Key Vault secrets during initial provisioning.')
param createPlaceholderSecrets bool = true

@description('Container image repository and tag for the backend image inside ACR (or full image URI when useExternalImages is true).')
param backendImageTag string = 'canopy-ledger/backend:latest'

@description('Container image repository and tag for the frontend image inside ACR (or full image URI when useExternalImages is true).')
param frontendImageTag string = 'canopy-ledger/frontend:latest'

@description('When true, treat backendImageTag and frontendImageTag as full external image URIs (e.g. ghcr.io/...) instead of prefixing the provisioned ACR login server.')
param useExternalImages bool = false

@description('Enable Microsoft Entra ID Built-in Authentication (Easy Auth) on the external frontend Container App.')
param enableEasyAuth bool = true

@description('Microsoft Entra ID single-tenant application (client) ID for frontend Easy Auth.')
param entraClientId string = ''

@description('Microsoft Entra ID tenant ID allowed to authenticate users.')
param entraTenantId string = tenant().tenantId

@description('Teams workflow environment variables and their corresponding Key Vault secret names.')
param teamsWorkflowSecrets array = [
  {
    envVarName: 'FINANCE_TEAMS_WORKFLOW'
    secretName: 'finance-teams-workflow'
  }
  {
    envVarName: 'PLATFORM_TEAMS_WORKFLOW'
    secretName: 'platform-teams-workflow'
  }
]

@description('Log Analytics retention in days.')
@minValue(30)
@maxValue(730)
param logRetentionInDays int = 30

@description('Minimum frontend Container App replicas.')
@minValue(0)
@maxValue(10)
param frontendMinReplicas int = 1

@description('Maximum frontend Container App replicas.')
@minValue(1)
@maxValue(10)
param frontendMaxReplicas int = 3

@description('Runtime CVE feed for the threat landscape: cvenow (outbound HTTPS to https://cve.now) or off.')
@allowed([
  'cvenow'
  'off'
])
param cveFeed string = 'cvenow'

@description('Resource tags applied to all provisioned resources.')
param tags object = {
  workload: 'canopy-ledger'
  environment: environmentName
  managedBy: 'bicep'
}

var uniqueSuffix = take(uniqueString(resourceGroup().id, workloadName, environmentName), 6)
var baseName = toLower('${workloadName}-${environmentName}-${uniqueSuffix}')
var compactPrefix = toLower(replace('${workloadName}${environmentName}', '-', ''))

// Globally unique names conforming to Azure naming length rules
var acrName = take('acr${compactPrefix}${uniqueSuffix}', 50)
var keyVaultName = take('kv-${workloadName}-${environmentName}-${uniqueSuffix}', 24)
var storageAccountName = take('st${compactPrefix}${uniqueSuffix}', 24)
var managedIdentityName = 'id-${baseName}'

var teamsWorkflowSecretNames = [for wf in teamsWorkflowSecrets: wf.secretName]

resource managedIdentity 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' = {
  name: managedIdentityName
  location: location
  tags: tags
}

module registry './modules/registry.bicep' = {
  name: 'deploy-registry'
  params: {
    name: acrName
    location: location
    skuName: acrSkuName
    managedIdentityPrincipalId: managedIdentity.properties.principalId
    tags: tags
  }
}

module keyVault './modules/keyvault.bicep' = {
  name: 'deploy-keyvault'
  params: {
    name: keyVaultName
    location: location
    managedIdentityPrincipalId: managedIdentity.properties.principalId
    enablePurgeProtection: enableKeyVaultPurgeProtection
    teamsWorkflowSecretNames: teamsWorkflowSecretNames
    createPlaceholderSecrets: createPlaceholderSecrets
    tags: tags
  }
}

var resolvedBackendImage = useExternalImages
  ? backendImageTag
  : '${registry.outputs.loginServer}/${backendImageTag}'
var resolvedFrontendImage = useExternalImages
  ? frontendImageTag
  : '${registry.outputs.loginServer}/${frontendImageTag}'

module containerApps './modules/container-apps.bicep' = {
  name: 'deploy-container-apps'
  params: {
    location: location
    baseName: baseName
    managedIdentityName: managedIdentity.name
    containerRegistryLoginServer: useExternalImages ? '' : registry.outputs.loginServer
    backendImage: resolvedBackendImage
    frontendImage: resolvedFrontendImage
    keyVaultUri: keyVault.outputs.vaultUri
    tenantConfigSecretUri: keyVault.outputs.tenantConfigSecretUri
    entraClientSecretUri: keyVault.outputs.entraClientSecretUri
    teamsWorkflowSecrets: teamsWorkflowSecrets
    storageAccountName: storageAccountName
    enableEasyAuth: enableEasyAuth
    entraClientId: entraClientId
    entraTenantId: entraTenantId
    logRetentionInDays: logRetentionInDays
    frontendMinReplicas: frontendMinReplicas
    frontendMaxReplicas: frontendMaxReplicas
    cveFeed: cveFeed
    tags: tags
  }
}

@description('External HTTPS URL of the Canopy Ledger frontend.')
output frontendUrl string = containerApps.outputs.frontendUrl

@description('Internal FQDN of the Canopy Ledger backend Container App.')
output backendInternalFqdn string = containerApps.outputs.backendInternalFqdn

@description('Azure Container Registry login server.')
output acrLoginServer string = registry.outputs.loginServer

@description('Azure Key Vault URI.')
output keyVaultUri string = keyVault.outputs.vaultUri

@description('User-assigned Managed Identity client ID (set managed_identity_client_id in tenant.json).')
output managedIdentityClientId string = managedIdentity.properties.clientId

@description('User-assigned Managed Identity principal ID (grant Reader and Tag Contributor RBAC roles to this principal).')
output managedIdentityPrincipalId string = managedIdentity.properties.principalId

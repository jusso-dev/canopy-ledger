@description('Name of the Azure Key Vault (3-24 characters, alphanumeric and hyphens).')
@minLength(3)
@maxLength(24)
param name string

@description('Azure region for the Key Vault.')
param location string

@description('Principal ID of the user-assigned Managed Identity granted Key Vault Secrets User.')
param managedIdentityPrincipalId string

@description('Enable purge protection on the Key Vault (recommended for production).')
param enablePurgeProtection bool = true

@description('Soft delete retention window in days (7-90).')
@minValue(7)
@maxValue(90)
param softDeleteRetentionInDays int = 90

@description('Key Vault secret names to seed as placeholders for Teams Workflow webhook URLs.')
param teamsWorkflowSecretNames string[] = [
  'finance-teams-workflow'
  'platform-teams-workflow'
]

@description('Key Vault secret name storing the mounted tenant.json configuration.')
param tenantConfigSecretName string = 'tenant-config'

@description('Key Vault secret name storing the Microsoft Entra Easy Auth client secret.')
param entraClientSecretName string = 'entra-client-secret'

@description('Create placeholder secrets during initial deployment so Container Apps secret references resolve before operators populate live values.')
param createPlaceholderSecrets bool = true

@description('Resource tags applied to the Key Vault.')
param tags object = {}

// Built-in Azure RBAC role: Key Vault Secrets User
var keyVaultSecretsUserRoleDefinitionId = '4633458b-17de-408a-b874-0445c86b69e6'

resource keyVault 'Microsoft.KeyVault/vaults@2023-07-01' = {
  name: name
  location: location
  tags: tags
  properties: {
    tenantId: tenant().tenantId
    sku: {
      family: 'A'
      name: 'standard'
    }
    enableRbacAuthorization: true
    enableSoftDelete: true
    softDeleteRetentionInDays: softDeleteRetentionInDays
    enablePurgeProtection: enablePurgeProtection ? true : null
    publicNetworkAccess: 'Enabled'
  }
}

resource secretsUserRoleAssignment 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(keyVault.id, managedIdentityPrincipalId, keyVaultSecretsUserRoleDefinitionId)
  scope: keyVault
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', keyVaultSecretsUserRoleDefinitionId)
    principalId: managedIdentityPrincipalId
    principalType: 'ServicePrincipal'
  }
}

resource teamsWorkflowPlaceholderSecrets 'Microsoft.KeyVault/vaults/secrets@2023-07-01' = [
  for secretName in teamsWorkflowSecretNames: if (createPlaceholderSecrets) {
    name: secretName
    parent: keyVault
    properties: {
      contentType: 'text/plain'
      value: 'REPLACE_WITH_TEAMS_WORKFLOW_URL'
    }
  }
]

resource tenantConfigPlaceholderSecret 'Microsoft.KeyVault/vaults/secrets@2023-07-01' = if (createPlaceholderSecrets) {
  name: tenantConfigSecretName
  parent: keyVault
  properties: {
    contentType: 'application/json'
    value: '{}'
  }
}

resource entraClientPlaceholderSecret 'Microsoft.KeyVault/vaults/secrets@2023-07-01' = if (createPlaceholderSecrets) {
  name: entraClientSecretName
  parent: keyVault
  properties: {
    contentType: 'text/plain'
    value: 'REPLACE_WITH_ENTRA_CLIENT_SECRET'
  }
}

@description('Resource ID of the Azure Key Vault.')
output keyVaultId string = keyVault.id

@description('Name of the Azure Key Vault.')
output keyVaultName string = keyVault.name

@description('HTTPS URI of the Azure Key Vault.')
output vaultUri string = keyVault.properties.vaultUri

@description('Versionless Key Vault secret URI for tenant.json.')
output tenantConfigSecretUri string = '${keyVault.properties.vaultUri}secrets/${tenantConfigSecretName}'

@description('Versionless Key Vault secret URI for the Entra Easy Auth client secret.')
output entraClientSecretUri string = '${keyVault.properties.vaultUri}secrets/${entraClientSecretName}'

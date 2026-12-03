@description('Object defining a Teams workflow environment variable backed by a Key Vault secret.')
type TeamsWorkflowSecret = {
  @description('Environment variable name referenced by workflow_env in tenant.json.')
  envVarName: string
  @description('Key Vault secret name storing the Teams Workflow URL.')
  secretName: string
}

@description('Azure region for all Container Apps resources.')
param location string

@description('Base name prefix used for Container Apps resources.')
param baseName string

@description('Name of the existing user-assigned Managed Identity in the resource group.')
param managedIdentityName string

@description('Azure Container Registry login server (for ACR pull with Managed Identity). Leave empty to pull from public registries such as GHCR.')
param containerRegistryLoginServer string = ''

@description('Full container image reference for the C# Azure Functions backend.')
param backendImage string

@description('Full container image reference for the React/Nginx frontend.')
param frontendImage string

@description('HTTPS URI of the Azure Key Vault (including trailing slash).')
param keyVaultUri string

@description('Versionless Key Vault secret URI for tenant.json.')
param tenantConfigSecretUri string

@description('Versionless Key Vault secret URI for the Microsoft Entra Easy Auth client secret.')
param entraClientSecretUri string

@description('List of Teams workflow secrets to expose as environment variables on the backend Container App.')
param teamsWorkflowSecrets TeamsWorkflowSecret[] = [
  {
    envVarName: 'FINANCE_TEAMS_WORKFLOW'
    secretName: 'finance-teams-workflow'
  }
  {
    envVarName: 'PLATFORM_TEAMS_WORKFLOW'
    secretName: 'platform-teams-workflow'
  }
]

@description('Storage account name (3-24 lowercase alphanumeric characters) for persistent SQLite data.')
@minLength(3)
@maxLength(24)
param storageAccountName string

@description('Enable Built-in Authentication (Easy Auth) with Microsoft Entra ID on the frontend Container App.')
param enableEasyAuth bool = true

@description('Microsoft Entra ID single-tenant application (client) ID for frontend Easy Auth.')
param entraClientId string = ''

@description('Microsoft Entra ID tenant ID allowed to authenticate users.')
param entraTenantId string = tenant().tenantId

@description('Log Analytics retention in days.')
@minValue(30)
@maxValue(730)
param logRetentionInDays int = 30

@description('Minimum number of frontend replicas.')
@minValue(0)
@maxValue(10)
param frontendMinReplicas int = 1

@description('Maximum number of frontend replicas.')
@minValue(1)
@maxValue(10)
param frontendMaxReplicas int = 3

@description('Runtime CVE feed for the threat landscape: cvenow (outbound HTTPS to https://cve.now) or off.')
@allowed([
  'cvenow'
  'off'
])
param cveFeed string = 'cvenow'

@description('Resource tags applied to all resources.')
param tags object = {}

var dataShareName = 'canopy-data'
var dataStorageMountName = 'canopy-data-storage'

resource managedIdentity 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' existing = {
  name: managedIdentityName
}

resource logAnalytics 'Microsoft.OperationalInsights/workspaces@2023-09-01' = {
  name: 'log-${baseName}'
  location: location
  tags: tags
  properties: {
    sku: {
      name: 'PerGB2018'
    }
    retentionInDays: logRetentionInDays
  }
}

resource storageAccount 'Microsoft.Storage/storageAccounts@2023-05-01' = {
  name: storageAccountName
  location: location
  tags: tags
  kind: 'StorageV2'
  sku: {
    name: 'Standard_LRS'
  }
  properties: {
    accessTier: 'Hot'
    allowBlobPublicAccess: false
    allowSharedKeyAccess: true
    minimumTlsVersion: 'TLS1_2'
    supportsHttpsTrafficOnly: true
  }
}

resource fileServices 'Microsoft.Storage/storageAccounts/fileServices@2023-05-01' = {
  name: 'default'
  parent: storageAccount
}

resource dataFileShare 'Microsoft.Storage/storageAccounts/fileServices/shares@2023-05-01' = {
  name: dataShareName
  parent: fileServices
  properties: {
    shareQuota: 5
  }
}

resource managedEnvironment 'Microsoft.App/managedEnvironments@2024-03-01' = {
  name: 'cae-${baseName}'
  location: location
  tags: tags
  properties: {
    appLogsConfiguration: {
      destination: 'log-analytics'
      logAnalyticsConfiguration: {
        customerId: logAnalytics.properties.customerId
        sharedKey: logAnalytics.listKeys().primarySharedKey
      }
    }
  }
}

resource envDataStorage 'Microsoft.App/managedEnvironments/storages@2024-03-01' = {
  name: dataStorageMountName
  parent: managedEnvironment
  properties: {
    azureFile: {
      accountName: storageAccount.name
      accountKey: storageAccount.listKeys().keys[0].value
      shareName: dataFileShare.name
      accessMode: 'ReadWrite'
    }
  }
}

var registryConfig = empty(containerRegistryLoginServer)
  ? []
  : [
      {
        server: containerRegistryLoginServer
        identity: managedIdentity.id
      }
    ]

var workflowSecretRefs = [
  for wf in teamsWorkflowSecrets: {
    name: toLower(wf.secretName)
    keyVaultUrl: '${keyVaultUri}secrets/${wf.secretName}'
    identity: managedIdentity.id
  }
]

var backendKeyVaultSecrets = concat(
  [
    {
      name: 'tenant-config'
      keyVaultUrl: tenantConfigSecretUri
      identity: managedIdentity.id
    }
  ],
  workflowSecretRefs
)

var workflowEnvVars = [
  for wf in teamsWorkflowSecrets: {
    name: wf.envVarName
    secretRef: toLower(wf.secretName)
  }
]

var backendEnvVars = concat(
  [
    {
      name: 'CANOPY_MODE'
      value: 'azure'
    }
    {
      name: 'CANOPY_CONFIG'
      value: '/config/tenant.json'
    }
    {
      name: 'CANOPY_DB'
      value: '/data/canopy.sqlite'
    }
    {
      name: 'CANOPY_ALLOW_CONTAINER_DEMO'
      value: 'false'
    }
    {
      // Vulnerability feed for runtime CVE lookups: cvenow (needs outbound HTTPS to cve.now) or off.
      name: 'CANOPY_CVE_FEED'
      value: cveFeed
    }
    {
      name: 'AZURE_CLIENT_ID'
      value: managedIdentity.properties.clientId
    }
  ],
  workflowEnvVars
)

resource backendApp 'Microsoft.App/containerApps@2024-03-01' = {
  name: 'ca-${baseName}-api'
  location: location
  tags: tags
  identity: {
    type: 'UserAssigned'
    userAssignedIdentities: {
      '${managedIdentity.id}': {}
    }
  }
  properties: {
    managedEnvironmentId: managedEnvironment.id
    configuration: {
      activeRevisionsMode: 'Single'
      ingress: {
        external: false
        targetPort: 80
        transport: 'http'
        allowInsecure: false
      }
      registries: registryConfig
      secrets: backendKeyVaultSecrets
    }
    template: {
      containers: [
        {
          name: 'backend'
          image: backendImage
          resources: {
            cpu: json('0.5')
            memory: '1Gi'
          }
          env: backendEnvVars
          volumeMounts: [
            {
              volumeName: 'canopy-data'
              mountPath: '/data'
            }
            {
              volumeName: 'canopy-config'
              mountPath: '/config'
            }
          ]
          probes: [
            {
              type: 'Startup'
              httpGet: {
                path: '/api/health'
                port: 80
                scheme: 'HTTP'
              }
              initialDelaySeconds: 5
              periodSeconds: 5
              failureThreshold: 12
            }
            {
              type: 'Readiness'
              httpGet: {
                path: '/api/health'
                port: 80
                scheme: 'HTTP'
              }
              periodSeconds: 10
              timeoutSeconds: 5
              failureThreshold: 3
            }
            {
              type: 'Liveness'
              httpGet: {
                path: '/api/health'
                port: 80
                scheme: 'HTTP'
              }
              initialDelaySeconds: 15
              periodSeconds: 30
              timeoutSeconds: 5
              failureThreshold: 3
            }
          ]
        }
      ]
      scale: {
        // Single replica protects the SQLite ledger file until migrating to Azure SQL / PostgreSQL.
        minReplicas: 1
        maxReplicas: 1
      }
      volumes: [
        {
          name: 'canopy-data'
          storageName: envDataStorage.name
          storageType: 'AzureFile'
        }
        {
          name: 'canopy-config'
          storageType: 'Secret'
          secrets: [
            {
              secretRef: 'tenant-config'
              path: 'tenant.json'
            }
          ]
        }
      ]
    }
  }
}

var frontendSecrets = enableEasyAuth
  ? [
      {
        name: 'microsoft-provider-authentication-secret'
        keyVaultUrl: entraClientSecretUri
        identity: managedIdentity.id
      }
    ]
  : []

resource frontendApp 'Microsoft.App/containerApps@2024-03-01' = {
  name: 'ca-${baseName}-web'
  location: location
  tags: tags
  identity: {
    type: 'UserAssigned'
    userAssignedIdentities: {
      '${managedIdentity.id}': {}
    }
  }
  properties: {
    managedEnvironmentId: managedEnvironment.id
    configuration: {
      activeRevisionsMode: 'Single'
      ingress: {
        external: true
        targetPort: 8080
        transport: 'http'
        allowInsecure: false
      }
      registries: registryConfig
      secrets: frontendSecrets
    }
    template: {
      containers: [
        {
          name: 'frontend'
          image: frontendImage
          resources: {
            cpu: json('0.25')
            memory: '0.5Gi'
          }
          env: [
            {
              name: 'BACKEND_UPSTREAM'
              value: 'https://${backendApp.properties.configuration.ingress.fqdn}'
            }
          ]
          probes: [
            {
              type: 'Readiness'
              httpGet: {
                path: '/'
                port: 8080
                scheme: 'HTTP'
              }
              periodSeconds: 10
              timeoutSeconds: 5
              failureThreshold: 3
            }
            {
              type: 'Liveness'
              httpGet: {
                path: '/'
                port: 8080
                scheme: 'HTTP'
              }
              initialDelaySeconds: 10
              periodSeconds: 30
              timeoutSeconds: 5
              failureThreshold: 3
            }
          ]
        }
      ]
      scale: {
        minReplicas: frontendMinReplicas
        maxReplicas: frontendMaxReplicas
      }
    }
  }
}

resource frontendAuthConfig 'Microsoft.App/containerApps/authConfigs@2024-03-01' = if (enableEasyAuth) {
  name: 'current'
  parent: frontendApp
  properties: {
    platform: {
      enabled: true
    }
    globalValidation: {
      unauthenticatedClientAction: 'RedirectToLoginPage'
      redirectToProvider: 'azureActiveDirectory'
    }
    identityProviders: {
      azureActiveDirectory: {
        enabled: true
        registration: {
          clientId: entraClientId
          clientSecretSettingName: 'microsoft-provider-authentication-secret'
          openIdIssuer: '${environment().authentication.loginEndpoint}${entraTenantId}/v2.0'
        }
        validation: {
          allowedAudiences: [
            'api://${entraClientId}'
            entraClientId
          ]
        }
      }
    }
    httpSettings: {
      requireHttps: true
      forwardProxy: {
        convention: 'Standard'
      }
    }
  }
}

@description('Resource ID of the Container Apps Environment.')
output managedEnvironmentId string = managedEnvironment.id

@description('Resource ID of the Log Analytics Workspace.')
output logAnalyticsWorkspaceId string = logAnalytics.id

@description('Internal FQDN of the backend Container App.')
output backendInternalFqdn string = backendApp.properties.configuration.ingress.fqdn

@description('External HTTPS URL of the frontend Container App.')
output frontendUrl string = 'https://${frontendApp.properties.configuration.ingress.fqdn}'

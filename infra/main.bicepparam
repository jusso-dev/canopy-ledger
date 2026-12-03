using './main.bicep'

// Pilot/production example parameters for Canopy Ledger.
// Copy or override values per environment before running `az deployment group what-if`.

param workloadName = 'canopy'
param environmentName = 'pilot'
param location = 'australiaeast'

// Use 'Standard' or 'Premium' for production workloads requiring geo-replication or private endpoints.
param acrSkuName = 'Basic'

// Keep true for production; set to false only for disposable sandbox resource groups.
param enableKeyVaultPurgeProtection = true
param createPlaceholderSecrets = true

// Default pulls from the provisioned ACR. Set useExternalImages = true to pull directly from GHCR.
param useExternalImages = false
param backendImageTag = 'canopy-ledger/backend:v1.0.0'
param frontendImageTag = 'canopy-ledger/frontend:v1.0.0'

// Single-tenant Microsoft Entra ID App Registration for Easy Auth on the external frontend.
// Replace with your Entra App Registration Application (client) ID.
param enableEasyAuth = true
param entraClientId = '00000000-0000-4000-8000-000000000000'

// Map each team's workflow_env (in tenant.json) to its Key Vault secret name.
param teamsWorkflowSecrets = [
  {
    envVarName: 'FINANCE_TEAMS_WORKFLOW'
    secretName: 'finance-teams-workflow'
  }
  {
    envVarName: 'PLATFORM_TEAMS_WORKFLOW'
    secretName: 'platform-teams-workflow'
  }
]

// Runtime CVE lookups for the threat landscape. 'cvenow' needs outbound HTTPS to https://cve.now.
param cveFeed = 'cvenow'

param logRetentionInDays = 30
param frontendMinReplicas = 1
param frontendMaxReplicas = 3

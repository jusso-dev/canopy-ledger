# Canopy Ledger Azure Infrastructure (Bicep)

This directory contains modular Bicep Infrastructure-as-Code templates for deploying Canopy Ledger to **Azure Container Apps** in a single-tenant Azure environment.

## Architecture

| Module | Resources | Key Security Controls |
| --- | --- | --- |
| [`main.bicep`](./main.bicep) | Resource-group orchestration & User-Assigned Managed Identity | Single UAMI for ACR pull, Key Vault reads, Azure Resource Graph discovery, and ARM tag writes |
| [`modules/registry.bicep`](./modules/registry.bicep) | Azure Container Registry + `AcrPull` RBAC role assignment | `adminUserEnabled: false`, anonymous pull disabled, Managed Identity pull only |
| [`modules/keyvault.bicep`](./modules/keyvault.bicep) | Azure Key Vault + `Key Vault Secrets User` RBAC role assignment + placeholder secrets | RBAC authorization enabled, soft delete (90d), purge protection enabled by default |
| [`modules/container-apps.bicep`](./modules/container-apps.bicep) | Log Analytics Workspace, Storage Account + File Share, Container Apps Environment, Backend Container App, Frontend Container App, Easy Auth (`authConfigs`) | Backend has **internal-only** ingress on port `80` (`CANOPY_MODE=azure`, single replica for SQLite safety, Key Vault secret refs); Frontend runs non-root Nginx on port `8080` with **external HTTPS-only** ingress, Microsoft Entra ID Easy Auth, and `BACKEND_UPSTREAM` forwarding `/api/*` to the backend's internal FQDN |

## Prerequisites

- [Azure CLI](https://learn.microsoft.com/cli/azure/install-azure-cli) with Bicep (`az bicep version`)
- A target Azure Resource Group
- A single-tenant Microsoft Entra ID App Registration (Client ID + Client Secret) for Easy Auth on the frontend Container App

## Validate Bicep templates locally

Compile the Bicep entry point and parameter file with zero warnings:

```sh
az bicep build --file infra/main.bicep --stdout > /dev/null
az bicep build-params --file infra/main.bicepparam --stdout > /dev/null
```

## Preview and deploy

1. Edit [`infra/main.bicepparam`](./main.bicepparam) with your environment name, region, container image tags, Entra ID `entraClientId`, and team workflow secret mappings.
2. Run a `what-if` preview against your target resource group:

```sh
RESOURCE_GROUP="rg-canopy-pilot"
LOCATION="australiaeast"

az group create --name "$RESOURCE_GROUP" --location "$LOCATION"

az deployment group what-if \
  --resource-group "$RESOURCE_GROUP" \
  --template-file infra/main.bicep \
  --parameters infra/main.bicepparam
```

3. Apply the deployment:

```sh
az deployment group create \
  --resource-group "$RESOURCE_GROUP" \
  --template-file infra/main.bicep \
  --parameters infra/main.bicepparam
```

4. Capture deployment outputs for post-deployment secret configuration and RBAC assignment:

```sh
MANAGED_IDENTITY_PRINCIPAL_ID=$(az deployment group show \
  --resource-group "$RESOURCE_GROUP" \
  --name main \
  --query properties.outputs.managedIdentityPrincipalId.value -o tsv)

MANAGED_IDENTITY_CLIENT_ID=$(az deployment group show \
  --resource-group "$RESOURCE_GROUP" \
  --name main \
  --query properties.outputs.managedIdentityClientId.value -o tsv)

KEY_VAULT_NAME=$(az deployment group show \
  --resource-group "$RESOURCE_GROUP" \
  --name main \
  --query properties.outputs.keyVaultUri.value -o tsv | sed -E 's|https://([^.]+)\..*|\1|')
```

## Populate Key Vault secrets

Populate the live secret values (never store webhook URLs, tenant configuration with user OIDs, or Entra client secrets in Git):

```sh
# 1. Tenant configuration (set managed_identity_client_id to $MANAGED_IDENTITY_CLIENT_ID)
az keyvault secret set \
  --vault-name "$KEY_VAULT_NAME" \
  --name tenant-config \
  --file ./tenant.local.json

# 2. Microsoft Entra ID Easy Auth client secret
az keyvault secret set \
  --vault-name "$KEY_VAULT_NAME" \
  --name entra-client-secret \
  --value "<ENTRA_APP_CLIENT_SECRET>"

# 3. Teams Workflow webhook URLs (matching workflow_env names in tenant.json)
az keyvault secret set \
  --vault-name "$KEY_VAULT_NAME" \
  --name finance-teams-workflow \
  --value "<FINANCE_TEAMS_WORKFLOW_URL>"

az keyvault secret set \
  --vault-name "$KEY_VAULT_NAME" \
  --name platform-teams-workflow \
  --value "<PLATFORM_TEAMS_WORKFLOW_URL>"
```

## Grant Azure RBAC roles for discovery and tag writes

Canopy Ledger's backend uses its User-Assigned Managed Identity for Azure Resource Graph discovery and ARM tag writes:

- **`Reader`** at each inventory subscription scope (read-only discovery)
- **`Tag Contributor`** strictly scoped to approved pilot/governed resource groups (never subscription-wide unless explicitly approved)

```sh
# Grant Reader on each subscription to scan
INVENTORY_SUBSCRIPTION_ID="<INVENTORY_SUBSCRIPTION_ID>"

az role assignment create \
  --assignee-object-id "$MANAGED_IDENTITY_PRINCIPAL_ID" \
  --assignee-principal-type ServicePrincipal \
  --role "Reader" \
  --scope "/subscriptions/${INVENTORY_SUBSCRIPTION_ID}"

# Grant Tag Contributor ONLY on approved resource groups for tag apply
PILOT_WORKLOAD_RG="<APPROVED_PILOT_RESOURCE_GROUP>"

az role assignment create \
  --assignee-object-id "$MANAGED_IDENTITY_PRINCIPAL_ID" \
  --assignee-principal-type ServicePrincipal \
  --role "Tag Contributor" \
  --scope "/subscriptions/${INVENTORY_SUBSCRIPTION_ID}/resourceGroups/${PILOT_WORKLOAD_RG}"
```

The threat landscape (compute catalogue, runtimes, network paths) uses the same `Reader` assignment. It needs no extra roles.

## Threat-intel egress

`cveFeed` (default `cvenow`) sets `CANOPY_CVE_FEED` on the backend. With `cvenow`, the backend calls `https://cve.now` during scans and sends only runtime stack and version strings. If outbound HTTPS is blocked, allow that host or deploy with:

```sh
az deployment group create ... --parameters cveFeed=off
```

With `off`, runtime lifecycle and exposure still work, and CVE cells show "CVE lookup disabled".

Full deployment guide: https://jusso-dev.github.io/canopy-ledger/deploy/

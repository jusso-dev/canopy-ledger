---
title: Deploy to Azure
description: Bicep deployment to Azure Container Apps with Key Vault, managed identity and Easy Auth.
---

# Deploy to Azure

The `infra/` Bicep templates deploy a single-tenant pilot to **Azure Container Apps**.

## What gets created

| Module | Resources |
|---|---|
| `modules/registry.bicep` | Azure Container Registry (admin user off), `AcrPull` for the managed identity |
| `modules/keyvault.bicep` | Key Vault with RBAC, soft delete and purge protection; placeholder secrets for `tenant.json`, the Entra client secret and Teams workflow URLs |
| `modules/container-apps.bicep` | Log Analytics, a storage account and file share for SQLite, the Container Apps environment, an **internal-only** backend and an **external HTTPS** frontend with Entra Easy Auth |

The backend is never exposed publicly. Nginx in the frontend container forwards `/api/*` to the backend's internal FQDN.

## 1. Validate

```sh
az bicep build --file infra/main.bicep --stdout >/dev/null
az bicep build-params --file infra/main.bicepparam --stdout >/dev/null
az deployment group what-if \
  --resource-group rg-canopy-pilot \
  --template-file infra/main.bicep \
  --parameters infra/main.bicepparam
```

## 2. Deploy

```sh
az deployment group create \
  --resource-group rg-canopy-pilot \
  --template-file infra/main.bicep \
  --parameters infra/main.bicepparam
```

Key parameters in `main.bicepparam`:

| Parameter | Purpose |
|---|---|
| `useExternalImages` | `true` pulls released images from GHCR instead of the new ACR |
| `backendImageTag` / `frontendImageTag` | Image references |
| `entraClientId` | Entra app registration (client) ID for Easy Auth |
| `teamsWorkflowSecrets` | Maps each `workflow_env` in `tenant.json` to a Key Vault secret name |
| `cveFeed` | `cvenow` (default) or `off` |

## 3. Populate secrets

Put the real `tenant.json` (see [Configuration](configuration.md)), the Entra client secret and each Teams workflow URL into the Key Vault secrets created by the deployment. The container apps reference them by versionless URI.

## 4. Grant RBAC

The backend's user-assigned managed identity needs:

| Role | Scope | Why |
|---|---|---|
| `Reader` | Each subscription in `subscriptions` | Resource Graph discovery, compute catalogue, Defender assessments |
| `Tag Contributor` | Approved pilot resource groups | Merge-only tag writes |
| Microsoft Graph `GroupMember.Read.All` | Tenant | Only when using `entra_group_id` / `operator_group_id` |

```sh
az role assignment create --assignee <principalId> --role Reader \
  --scope /subscriptions/<subscriptionId>
az role assignment create --assignee <principalId> --role "Tag Contributor" \
  --scope /subscriptions/<subscriptionId>/resourceGroups/<rg>
```

The threat landscape needs **no extra roles**.

## 5. Network egress

With `cveFeed = 'cvenow'` the backend needs outbound HTTPS to `https://cve.now`. If your environment blocks egress, either allow that host or deploy with `cveFeed = 'off'`. Lifecycle and exposure keep working; CVE cells show *CVE lookup disabled*.

## 6. Verify

1. Open the frontend URL in a fresh browser session. Entra sign-in should be required, and an unlisted user should see *Access not granted*.
2. Run **Preflight check**. Every check, including `threat_intel`, should be `ok` or a warning you understand.
3. **Run scan**, then check the threat landscape against the Portal (*Configuration → Stack settings*) for a sample of apps.

## Persistence

| Mode | Settings |
|---|---|
| Single replica | `CANOPY_DB_PROVIDER=sqlite`, `CANOPY_DB=/data/canopy.sqlite` on the file share (the default) |
| Multiple replicas | `CANOPY_DB_PROVIDER=postgres`, `CANOPY_DB_CONNECTION_STRING`, optionally `CANOPY_DB_USE_MANAGED_IDENTITY=true` |

Schema changes are additive and applied on start-up, including the `resources.compute` column added for the threat landscape.

## Scheduled sync

Set `AzureWebJobsStorage`, `CANOPY_SYNC_CRON` (default `0 0 * * * *`, hourly) and `AzureWebJobs.ScheduledGovernanceSync.Disabled=false`. Each run scans and then sends cards.

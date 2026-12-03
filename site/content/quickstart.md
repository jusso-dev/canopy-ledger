---
title: Quickstart
description: Run Canopy Ledger locally with Docker Compose and synthetic Azure data.
---

# Quickstart

Run the full stack on your machine with six synthetic Azure resources. You don't need an Azure subscription.

## Requirements

- Docker Engine or Docker Desktop with Compose v2
- About 2 GB of free disk for the images

## Start the stack

```sh
git clone https://github.com/jusso-dev/canopy-ledger.git
cd canopy-ledger
docker compose up --build
```

Open **http://localhost:8080**. The Functions host also answers on **http://localhost:7071/api/health**.

The backend starts in demo mode (`CANOPY_MODE=demo`), seeds a SQLite database on a named volume, and uses an offline CVE snapshot, so nothing leaves your machine.

## Take the tour

1. **Threat landscape.** The runtime table shows `.NET 6.0` and `Node.js 20`, both past end of life. `Node.js 20` carries a CISA KEV-listed CVE and sits behind an Application Gateway. `.NET 6.0` is reachable from any internet address.
2. **Workloads → Payroll.** The *Runtimes & threat exposure* panel shows the runtime string Azure reports (`DOTNETCORE|6.0`), its support status, matched CVEs with fixed versions, and the observed network path.
3. **Switch role.** Use the footer to become the *Finance Systems reviewer*. Open Payroll, choose a data classification and outage impact, then **Confirm workload**.
4. **Switch back to Operations.** Open Payroll and choose **Preview tag changes**. Check the before/after diff, then **Apply**. Open **Audit history** to see every step.
5. **Run scan** and **Send review cards** from the register. Demo mode records card delivery without calling Teams.

## Reset

```sh
docker compose down -v
```

`-v` removes the SQLite volume, so the next `up` reseeds from scratch.

## Run without Docker

You'll need the .NET 10 SDK, Node 22+ and Azure Functions Core Tools v4.

```sh
# backend
dotnet build CanopyLedger.sln
cd backend/Canopy.Functions && CANOPY_AUTO_SEED_DEMO=true func start

# frontend (another terminal)
cd frontend && npm ci && npm run dev
```

The Vite dev server proxies `/api` to `http://localhost:7071`. Override it with `VITE_API_ORIGIN`.

## Run the tests

```sh
dotnet test CanopyLedger.sln --configuration Release
cd frontend && npm test
```

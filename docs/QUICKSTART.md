# Quick Start Guide — SportRental (`RentSpot`)

Get the unified **`.NET 11` Blazor Web App** (Public Marketplace + Partner Admin Panel + REST API + SignalR) running locally in under 5 minutes.

---

## Architecture at a Glance

A single process (**`SportRental.Admin`**) hosts the entire platform:
- **Public Marketplace (`Static SSR` + `InteractiveAuto`):** `/`, `/home`, `/products`, `/map`, `/cart`, `/checkout`
- **Partner Admin Suite (`InteractiveServer`):** `/dashboard`, `/admin/*`
- **Ephemeral Demo Sandbox:** `/Account/Demo` (one-click pre-seeded rental shop; outbound SMS/email suppressed)
- **REST API & SignalR:** `/api/*`, `/hubs/rentals`, `/swagger` (`Development` only), `/health`

---

## Prerequisites

- [**.NET 11 SDK**](https://dotnet.microsoft.com/download) (`net11.0`)
- [**PostgreSQL 16 or 17**](https://www.postgresql.org/download/)
- *(Optional)* **Azure CLI** (`az login`) if loading secrets from Azure Key Vault
- *(Optional)* **Node.js 20+** only when rebuilding TailwindCSS or running Playwright E2E locally

---

## Step 1: Clone & Restore

```bash
git clone https://github.com/DamianTarnowski/SportRental.git
cd SportRental

# Verifies NuGet lockfiles and SHA-256 hashes of pinned Ziarno packages
dotnet restore SportRentalHybrid.sln
```

---

## Step 2: Configure Local Secrets

Never place credentials in tracked `appsettings*.json` files. Choose **Option A** (`dotnet user-secrets`) or **Option B** (`appsettings.Development.json` from the example template):

### Option A — `dotnet user-secrets` (Recommended)
```bash
dotnet user-secrets --project SportRental.Admin set "KeyVault:Url" ""
dotnet user-secrets --project SportRental.Admin set "ConnectionStrings:DefaultConnection" "Host=localhost;Port=5432;Database=sportrental_dev;Username=postgres;Password=YOUR_PASSWORD"
dotnet user-secrets --project SportRental.Admin set "Jwt:SigningKey" "dev-only-local-jwt-signing-key-minimum-32-chars!"
dotnet user-secrets --project SportRental.Admin set "Admin:DevPassword" "DevPass2026!Strong"
```

### Option B — Untracked `appsettings.Development.json`
```bash
cp appsettings.Development.json.example SportRental.Admin/appsettings.Development.json
```
Edit `SportRental.Admin/appsettings.Development.json` locally (it is gitignored).

---

## Step 3: Apply EF Core Migrations & Run

```bash
dotnet ef database update \
  --project SportRental.Infrastructure \
  --startup-project SportRental.Admin

dotnet run --project SportRental.Admin --urls "http://localhost:5001"
```

---

## Step 4: Explore the Platform

1. **Public Marketplace:** `http://localhost:5001/home` & `http://localhost:5001/products`
2. **Instant Demo Partner Panel:** `http://localhost:5001/Account/Demo`
3. **Interactive OpenAPI Explorer (`Development`):** `http://localhost:5001/swagger`
4. **Health Probe:** `http://localhost:5001/health`

---

## Next Steps

- [**Developer Guide (`doc/DEVELOPER_GUIDE.md`)**](../doc/DEVELOPER_GUIDE.md)
- [**System Architecture (`doc/ARCHITECTURE.md`)**](../doc/ARCHITECTURE.md)
- [**REST API Reference (`doc/API_DOCUMENTATION.md`)**](../doc/API_DOCUMENTATION.md)
- [**Testing & Kombajn Gate (`doc/TESTING_GUIDE.md`)**](../doc/TESTING_GUIDE.md)
- [**Azure Linux Deployment (`doc/AZURE_DEPLOYMENT.md`)**](../doc/AZURE_DEPLOYMENT.md)
- [**Security Policy (`SECURITY.md`)**](../SECURITY.md)

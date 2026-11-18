# Przewodnik konfiguracji infrastruktury Azure — SportRental (RentSpot)

Szczegółowa instrukcja utworzenia od podstaw środowiska produkcyjnego na Microsoft Azure dla zunifikowanej aplikacji **SportRental** (`.NET 11` Blazor Web App). Bieżąca procedura wdrożenia paczki ZIP jest opisana skrótowo w [doc/AZURE_DEPLOYMENT.md](../AZURE_DEPLOYMENT.md).

> [!NOTE]
> Wszystkie nazwy zasobów w przykładach (`<RESOURCE_GROUP>`, `<APP_SERVICE_NAME>`, `<KEY_VAULT_NAME>`, `<POSTGRES_SERVER>`, `<STORAGE_ACCOUNT>`) są symboliczne — zastąp je własnymi nazwami zgodnymi z konwencją Twojej subskrypcji. Nigdy nie zapisuj prawdziwych haseł ani connection stringów w plikach repozytorium.

---

## Docelowa topologia chmurowa

```mermaid
flowchart TB
    Internet["Użytkownicy / Przeglądarki"] -->|HTTPS 443| App["Azure App Service (Linux)<br/>SportRental.Admin (.NET 11)<br/>SSR + InteractiveAuto + InteractiveServer + /api/*"]
    App -->|Managed Identity RBAC| KV["Azure Key Vault<br/>(Sekrety konfiguracji)"]
    App -->|Npgsql TLS| PG[("Azure Database for PostgreSQL<br/>Flexible Server")]
    App -->|Azure.Storage.Blobs| Blob["Azure Blob Storage<br/>(Zdjęcia w400/w800/w1280 + PDF)"]
    App -->|Vol /home/data| DP["Trwałe klucze DataProtection"]
```

Pojedynczy **Azure App Service (Linux)** hostuje zarówno serwer Blazor, zasoby `InteractiveWebAssembly` (`SportRental.Client`), jak i REST API `/api/*` oraz huby SignalR. Osobne usługi Azure Static Web Apps, `sportrental-api` oraz `sportrental-media` nie są używane.

---

## Krok 1: Grupa zasobów i baza PostgreSQL Flexible Server

```bash
az login
az account set --subscription "<SUBSCRIPTION_ID>"

# 1. Grupa zasobów (np. Poland Central lub West Europe)
az group create \
  --name "<RESOURCE_GROUP>" \
  --location polandcentral

# 2. Serwer PostgreSQL 17 (Flexible Server)
az postgres flexible-server create \
  --name "<POSTGRES_SERVER>" \
  --resource-group "<RESOURCE_GROUP>" \
  --location polandcentral \
  --admin-user "<DB_ADMIN_USER>" \
  --admin-password "<SILNE_HASLO_DB>" \
  --sku-name Standard_B1ms \
  --tier Burstable \
  --storage-size 32 \
  --version 17

# 3. Baza danych aplikacji
az postgres flexible-server db create \
  --resource-group "<RESOURCE_GROUP>" \
  --server-name "<POSTGRES_SERVER>" \
  --database-name sportrental
```

---

## Krok 2: Konto Azure Blob Storage

Szczegółowa konfiguracja kontenerów znajduje się w [AZURE_BLOB_STORAGE_SETUP.md](AZURE_BLOB_STORAGE_SETUP.md). Skrót CLI:

```bash
az storage account create \
  --name "<STORAGE_ACCOUNT>" \
  --resource-group "<RESOURCE_GROUP>" \
  --location polandcentral \
  --sku Standard_LRS \
  --kind StorageV2 \
  --min-tls-version TLS1_2
```

---

## Krok 3: Azure Key Vault (model RBAC)

```bash
az keyvault create \
  --name "<KEY_VAULT_NAME>" \
  --resource-group "<RESOURCE_GROUP>" \
  --location polandcentral \
  --enable-rbac-authorization true

# Zapisanie sekretów (podwójny myślnik '--' mapuje się na ':' w IConfiguration)
az keyvault secret set --vault-name "<KEY_VAULT_NAME>" \
  --name "ConnectionStrings--DefaultConnection" \
  --value "Host=<POSTGRES_SERVER>.postgres.database.azure.com;Port=5432;Database=sportrental;Username=<DB_ADMIN_USER>;Password=<SILNE_HASLO_DB>;SSL Mode=Require"

az keyvault secret set --vault-name "<KEY_VAULT_NAME>" \
  --name "Jwt--SigningKey" \
  --value "<LOSOWY_KLUCZ_MIN_32_ZNAKI>"
```

Dodaj analogicznie sekrety `Storage--AzureBlob--ConnectionString`, `Stripe--SecretKey`, `Stripe--WebhookSecret`, `Email--Smtp--Password` oraz `Sms--SmsApi--ApiToken`.

---

## Krok 4: Plan i usługa Azure App Service (Linux)

```bash
# 1. Plan Linux (np. B1 lub wyższy dla stałej dostępności WebSockets / Always On)
az appservice plan create \
  --name "<APP_SERVICE_PLAN>" \
  --resource-group "<RESOURCE_GROUP>" \
  --location polandcentral \
  --sku B1 \
  --is-linux

# 2. Utworzenie Web App
az webapp create \
  --name "<APP_SERVICE_NAME>" \
  --resource-group "<RESOURCE_GROUP>" \
  --plan "<APP_SERVICE_PLAN>" \
  --runtime "DOTNETCORE:11.0"

# 3. Włączenie tożsamości zarządzanej i nadanie roli Key Vault Secrets User
az webapp identity assign \
  --name "<APP_SERVICE_NAME>" \
  --resource-group "<RESOURCE_GROUP>"

PRINCIPAL_ID=$(az webapp identity show \
  --name "<APP_SERVICE_NAME>" \
  --resource-group "<RESOURCE_GROUP>" \
  --query principalId -o tsv)

az role assignment create \
  --role "Key Vault Secrets User" \
  --assignee "$PRINCIPAL_ID" \
  --scope "/subscriptions/<SUBSCRIPTION_ID>/resourceGroups/<RESOURCE_GROUP>/providers/Microsoft.KeyVault/vaults/<KEY_VAULT_NAME>"

# 4. Konfiguracja WebSockets, HTTPS i zmiennych środowiskowych
az webapp config set \
  --name "<APP_SERVICE_NAME>" \
  --resource-group "<RESOURCE_GROUP>" \
  --web-sockets-enabled true \
  --always-on true

az webapp update \
  --name "<APP_SERVICE_NAME>" \
  --resource-group "<RESOURCE_GROUP>" \
  --https-only true

az webapp config appsettings set \
  --name "<APP_SERVICE_NAME>" \
  --resource-group "<RESOURCE_GROUP>" \
  --settings \
    "ASPNETCORE_ENVIRONMENT=Production" \
    "KeyVault__Url=https://<KEY_VAULT_NAME>.vault.azure.net/" \
    "Storage__Provider=AzureBlob" \
    "DataProtection__KeysDirectory=/home/data/dpkeys" \
    "WEBSITES_ENABLE_APP_SERVICE_STORAGE=true"
```

---

## Krok 5: Publikacja i uruchomienie

```bash
dotnet publish SportRental.Admin/SportRental.Admin.csproj \
  -c Release \
  --runtime linux-x64 \
  --self-contained false \
  -o ./publish/linux

(cd ./publish/linux && zip -r ../app.zip .)

az webapp deploy \
  --resource-group "<RESOURCE_GROUP>" \
  --name "<APP_SERVICE_NAME>" \
  --src-path ./publish/app.zip \
  --type zip \
  --clean true
```

Przy starcie aplikacja automatycznie pobiera sekrety z Key Vault, wykonuje migracje `ApplicationDbContext` na PostgreSQL i udostępnia endpoint kontrolny `/health`.

---

## Rozwiązywanie typowych problemów

| Objaw | Przyczyna i rozwiązanie |
|---|---|
| Błąd startu i brak dostępu do Key Vault (`403 Forbidden`) | Sprawdź przypisanie roli RBAC `Key Vault Secrets User` dla `principalId` App Service oraz odczekaj 1–3 minuty na propagację uprawnień Azure AD. |
| Wylogowywanie użytkowników lub wygasanie tokenów OAuth po restarcie | Upewnij się, że ustawiono `WEBSITES_ENABLE_APP_SERVICE_STORAGE=true` oraz `DataProtection__KeysDirectory=/home/data/dpkeys`. |
| Obwody Blazor zrywają połączenie | Włącz `WebSockets` (`--web-sockets-enabled true`) oraz `ARR Affinity` przy skalowaniu do wielu instancji. |
| Błąd migracji `must be owner of table` w PostgreSQL | Wykonaj jednorazowo w `psql`: `REASSIGN OWNED BY <stary_wlasciciel> TO <uzytkownik_apki>;`. |

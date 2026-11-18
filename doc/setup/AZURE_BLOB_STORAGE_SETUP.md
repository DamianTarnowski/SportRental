# Konfiguracja Azure Blob Storage — SportRental (`RentSpot`)

Instrukcja konfiguracji produkcyjnego magazynu plików **Azure Blob Storage** (`Azure.Storage.Blobs 12.25.1`) dla zdjęć katalogowych (`SkiaSharp` `w400`/`w800`/`w1280`) oraz odizolowanych dokumentów prywatnych PDF (umowy najmu i faktury VAT).

---

## Architektura przechowywania plików (`IFileStorage`)

Aplikacja rozdziela pliki publiczne od dokumentów zawierających dane osobowe:

1. **Zasoby publiczne (`images/products/*`, `images/tenants/*`):**
   - warianty responsywne `w400`, `w800`, `w1280` oraz oryginał generowane w pamięci przez `ImageVariantService` (`SkiaSharp 2.88.9`, licencja MIT),
   - serwowane z nagłówkiem `Cache-Control: public, max-age=604800`.
2. **Dokumenty prywatne (`contracts/*`, `rentals/*`, `invoices/*`):**
   - w chmurze zapisywane w prywatnym kontenerze (`PublicAccessType.None`) i udostępniane wyłącznie przez krótkotrwałe tokeny SAS (10 minut) lub podpisany endpoint `/api/private-files/{token}` (`ITimeLimitedDataProtector`, `Cache-Control: private, no-store`),
   - lokalnie (`Storage:Provider=AppData`) zapisywane w podkatalogu `_private`, niedostępnym przez statyczne mapowanie `/files/*` (`404 Not Found`).

> [!NOTE]
> Historyczny mikroserwis `MediaStorage` został wycofany i usunięty z architektury — zapis oraz odczyt odbywają się bezpośrednio z procesu `SportRental.Admin`.

---

## Krok 1: Utworzenie konta Azure Storage

```bash
az login

az storage account create \
  --name "<STORAGE_ACCOUNT_NAME>" \
  --resource-group "<RESOURCE_GROUP>" \
  --location polandcentral \
  --sku Standard_LRS \
  --kind StorageV2 \
  --min-tls-version TLS1_2 \
  --allow-blob-public-access true
```

Pobranie connection stringa do zapisania w sejfie **Azure Key Vault**:

```bash
CONN_STR=$(az storage account show-connection-string \
  --name "<STORAGE_ACCOUNT_NAME>" \
  --resource-group "<RESOURCE_GROUP>" \
  --query connectionString -o tsv)
```

---

## Krok 2: Zapisanie sekretu w Azure Key Vault (Produkcja) lub User Secrets (Dev)

> [!IMPORTANT]
> Nigdy nie umieszczaj `Storage:AzureBlob:ConnectionString` w śledzonych plikach `appsettings*.json`.

### Produkcja — Azure Key Vault (`--` mapuje się na `:`)
```bash
az keyvault secret set \
  --vault-name "<KEY_VAULT_NAME>" \
  --name "Storage--AzureBlob--ConnectionString" \
  --value "$CONN_STR"
```

W zmiennych środowiskowych Azure App Service ustaw:
```bash
az webapp config appsettings set \
  --resource-group "<RESOURCE_GROUP>" \
  --name "<APP_SERVICE_NAME>" \
  --settings \
    "Storage__Provider=AzureBlob" \
    "Storage__AzureBlob__ContainerName=sportrental-images"
```

### Rozwój lokalny — `dotnet user-secrets` (lub domyślny magazyn `AppData`)
Bez konfiguracji chmury aplikacja automatycznie korzysta z lokalnego katalogu `App_Data` (`Storage:Provider=AppData`). Aby testować Azure Blob lokalnie:

```bash
dotnet user-secrets --project SportRental.Admin set "Storage:Provider" "AzureBlob"
dotnet user-secrets --project SportRental.Admin set "Storage:AzureBlob:ConnectionString" "<TWOJ_CONNECTION_STRING>"
```

---

## Krok 3: Opcjonalne podpięcie CDN (`PublicBaseUrl`)

Jeżeli przed publicznym kontenerem obrazów działa usługa CDN (np. Cloudflare lub Azure Front Door), ustaw bazowy adres publiczny:

```bash
az webapp config appsettings set \
  --resource-group "<RESOURCE_GROUP>" \
  --name "<APP_SERVICE_NAME>" \
  --settings "Storage__AzureBlob__PublicBaseUrl=https://cdn.twojadomena.pl/sportrental-images"
```

---

## Powiązana dokumentacja

- [**Zarządzanie mediami i kodami Code 128 (`doc/MEDIA_FEATURES.md`)**](../MEDIA_FEATURES.md)
- [**Konfiguracja Azure Key Vault (`AZURE_KEY_VAULT_SETUP.md`)**](AZURE_KEY_VAULT_SETUP.md)
- [**Wdrożenie na Azure App Service Linux (`doc/AZURE_DEPLOYMENT.md`)**](../AZURE_DEPLOYMENT.md)

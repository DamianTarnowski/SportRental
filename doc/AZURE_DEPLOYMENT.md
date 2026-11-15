# Wdrożenie na Microsoft Azure — SportRental (RentSpot)

Instrukcja publikacji zunifikowanej aplikacji **SportRental** (`.NET 11` Blazor Web App) na **Azure App Service (Linux)**.

> [!IMPORTANT]
> Repo jest publiczne — w tym dokumencie używamy wyłącznie zastępczych nazw zasobów (`<APP_SERVICE_NAME>`, `<RESOURCE_GROUP>`, `<KEY_VAULT_NAME>`, `<POSTGRES_HOST>`). Konkretne nazwy zasobów produkcyjnych znajdują się wyłącznie w prywatnych notatkach utrzymaniowych.

---

## Architektura wdrożeniowa (jeden proces Linux App Service)

Od czasu migracji na `.NET 11` i natywny **Blazor Web App** (`Static SSR` + `InteractiveAuto` + `InteractiveServer`), cała platforma wdrażana jest jako **pojedyncza aplikacja `SportRental.Admin` (`SportRental.dll`)** na **Azure App Service (Linux)**:

- **Jedna domena / jeden App Service:** obsługuje strony publiczne, marketplace klienta (`SportRental.Client` przez `InteractiveAuto`), panel administracyjny (`/dashboard`, `/admin/*`), SignalR (`/hubs/rentals`) oraz REST API (`/api/*`) — bez konieczności utrzymywania osobnego Azure Static Web Apps ani konfiguracji cross-origin CORS.
- **Azure Key Vault + Managed Identity:** wszystkie sekrety produkcyjne pobierane są przy starcie przez `DefaultAzureCredential` (rola RBAC `Key Vault Secrets User`).
- **Azure Database for PostgreSQL (Flexible Server):** automatyczne wykonanie migracji EF Core przy starcie aplikacji.
- **Azure Blob Storage:** przechowywanie zdjęć produktów (warianty `w400`/`w800`/`w1280`), logotypów oraz dokumentów PDF.
- **Trwałe klucze DataProtection:** zapisywane w `/home/data` na wolumenie App Service Linux, dzięki czemu sesje uwierzytelniania, tokeny OAuth (`enc:v1:...`) i podpisane linki PDF przetrwają restarty instancji.
- **Reverse Proxy (`ForwardedHeadersMiddleware`):** aplikacja ufa nagłówkom `X-Forwarded-For` i `X-Forwarded-Proto` z sieci link-local Azure App Service (`169.254.0.0/16`) oraz sieci prywatnych.

> [!WARNING]
> Starszy hosting Windows App Service oraz osobny hosting klienta na Azure Static Web Apps są **wycofane (deprecated)** — nie należy do nich publikować. Nie używamy również GitHub Actions; źródłem prawdy do wdrożenia jest lokalna gałąź `main` po zielonej weryfikacji bramki jakości.

---

## Wymagana konfiguracja Azure App Service (Linux)

### 1. Zmienne aplikacyjne (`App Settings`)
W panelu Azure App Service → *Environment variables* ustaw wyłącznie wskaźniki konfiguracyjne (bez sekretów!):

```bash
az webapp config appsettings set \
  --resource-group "<RESOURCE_GROUP>" \
  --name "<APP_SERVICE_NAME>" \
  --settings \
    "ASPNETCORE_ENVIRONMENT=Production" \
    "KeyVault__Url=https://<KEY_VAULT_NAME>.vault.azure.net/" \
    "Storage__Provider=AzureBlob" \
    "DataProtection__KeysDirectory=/home/data/dpkeys" \
    "WEBSITES_ENABLE_APP_SERVICE_STORAGE=true"
```

Włącz również obsługę **WebSockets** (wymagane dla obwodów Blazor `InteractiveServer` / `InteractiveAuto` oraz huba SignalR `/hubs/rentals`) oraz `HTTPS Only`:

```bash
az webapp config set \
  --resource-group "<RESOURCE_GROUP>" \
  --name "<APP_SERVICE_NAME>" \
  --web-sockets-enabled true \
  --always-on true

az webapp update \
  --resource-group "<RESOURCE_GROUP>" \
  --name "<APP_SERVICE_NAME>" \
  --https-only true
```

### 2. Uprawnienia Managed Identity do Azure Key Vault
```bash
az webapp identity assign \
  --resource-group "<RESOURCE_GROUP>" \
  --name "<APP_SERVICE_NAME>"

PRINCIPAL_ID=$(az webapp identity show \
  --resource-group "<RESOURCE_GROUP>" \
  --name "<APP_SERVICE_NAME>" \
  --query principalId -o tsv)

az role assignment create \
  --role "Key Vault Secrets User" \
  --assignee "$PRINCIPAL_ID" \
  --scope "/subscriptions/<SUBSCRIPTION_ID>/resourceGroups/<RESOURCE_GROUP>/providers/Microsoft.KeyVault/vaults/<KEY_VAULT_NAME>"
```

### 3. Wymagane sekrety w Azure Key Vault
- `ConnectionStrings--DefaultConnection` — połączenie do Azure Database for PostgreSQL (`SSL Mode=Require`).
- `Storage--AzureBlob--ConnectionString` — konto Azure Blob Storage.
- `Jwt--SigningKey` — losowy klucz podpisu JWT (min. 256 bitów).
- `Stripe--SecretKey`, `Stripe--PublishableKey`, `Stripe--WebhookSecret` — klucze bramki płatniczej Stripe.
- `Email--Smtp--Host`, `Email--Smtp--Port`, `Email--Smtp--Username`, `Email--Smtp--Password`, `Email--Smtp--Enabled`.
- `Sms--SmsApi--ApiToken` (gdy `Sms:Provider=SmsApi`).
- Klucze dostawcy modeli AI (`Ziarno`) oraz opcjonalnie `GoogleCalendar--ClientId` / `GoogleCalendar--ClientSecret`.

---

## Procedura publikacji (`linux-x64`, `--self-contained false`)

Publikację wykonujemy z czystego stanu lokalnej gałęzi `main` po przejściu pełnej bramki `kombajn gate`:

```powershell
# 1. Publikacja zunifikowanego hosta (zawiera skompilowane zasoby SportRental.Client WebAssembly)
Remove-Item "./publish/linux" -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item "./publish/app.zip" -Force -ErrorAction SilentlyContinue

dotnet publish SportRental.Admin/SportRental.Admin.csproj `
  -c Release `
  --runtime linux-x64 `
  --self-contained false `
  -o ./publish/linux

# 2. Spakowanie paczki wdrożeniowej
Compress-Archive -Path "./publish/linux/*" -DestinationPath "./publish/app.zip" -Force

# 3. Wdrożenie na Azure App Service (Linux) z wyczyszczeniem poprzednich plików
az webapp deploy `
  --resource-group "<RESOURCE_GROUP>" `
  --name "<APP_SERVICE_NAME>" `
  --src-path ./publish/app.zip `
  --type zip `
  --clean true
```

---

## Weryfikacja po wdrożeniu (Smoke Check)

1. `GET https://<TWOJA_DOMENA>/health` → status `200 Healthy`.
2. `GET https://<TWOJA_DOMENA>/home` oraz `/products` → poprawne ładowanie arkuszy DS v2, obrazów i przełączenie komponentów `InteractiveAuto` bez błędów w konsoli przeglądarki.
3. `GET https://<TWOJA_DOMENA>/robots.txt` oraz `/sitemap.xml` → poprawne odpowiedzi `200 OK`.
4. Logowanie partnera pod `/Account/Login` → dostęp do `/dashboard` i nawiązanie połączenia WebSocket SignalR.
5. Podgląd strumienia logów w razie diagnostyki:
   ```bash
   az webapp log tail --resource-group "<RESOURCE_GROUP>" --name "<APP_SERVICE_NAME>"
   ```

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
- **Trwałe klucze DataProtection (fail-closed):** zapisywane w `/home/data/dpkeys` na wolumenie App Service Linux (przy starcie w `Production` weryfikowane jest realne prawo zapisu), dzięki czemu sesje uwierzytelniania, tokeny OAuth (`enc:v1:...`), kanały iCal i podpisane linki PDF przetrwają restarty instancji.
- **Wieloinstancyjna ochrona zadań w tle:** cykliczne serwisy (`RentalReminderService`, `ReviewRequestService`, `ExpiredHoldsCleaner`, `DemoTenantCleanupService`) używają rozproszonych blokad doradczych PostgreSQL (`pg_try_advisory_lock`) na dedykowanym połączeniu (`Pooling=false;Keepalive=30`, bezpośredni port `5432` bez PgBouncer transaction pooling), co zapobiega dublowaniu powiadomień SMS/e-mail podczas rolling deployu lub skalowania.
- **Reverse Proxy (`ForwardedHeadersMiddleware`):** aplikacja ufa nagłówkom `X-Forwarded-For` i `X-Forwarded-Proto` z sieci link-local Azure App Service (`169.254.0.0/16`) oraz sieci prywatnych.
- **Audyt gotowości przy starcie i telemetria OTLP:** przy każdym starcie w `Production` host loguje bezsekretny raport `Production readiness audit` oraz udostępnia `/health/ready` (`Healthy` / `Degraded`); binaria zawierają natywny eksporter OpenTelemetry OTLP (`OTEL_EXPORTER_OTLP_ENDPOINT`).

> [!TIP]
> Pełną listę kontrolną przed ruchem komercyjnym (dane Operatora `Legal__*`, domena kanoniczna, Stripe LIVE, backupy PostgreSQL, alerty 5xx) znajdziesz w [PRODUCTION_GO_LIVE_CHECKLIST.md](PRODUCTION_GO_LIVE_CHECKLIST.md).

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
*(Jeśli używasz User-Assigned Managed Identity zamiast System-Assigned, ustaw dodatkowo w App Settings zmienną `AZURE_CLIENT_ID=<USER_ASSIGNED_MI_CLIENT_ID>`).*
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

## Procedura publikacji (`linux-x64`)

Publikację wykonujemy z czystego stanu lokalnej gałęzi `main` po przejściu pełnej bramki `kombajn gate` oraz wykonaniu backupu PostgreSQL. Użyj `--self-contained false`, gdy runtime `.NET 11` jest już preinstalowany na hoście App Service Linux, albo `--self-contained true` (`-SelfContained`), gdy host jeszcze go nie posiada:

```powershell
# Gotowy skrypt z kontrolą czystego Gita i gałęzi main:
pwsh scripts/deploy/publish-azure-linux.ps1        # lub dodaj -SelfContained

# Wdrożenie na Azure App Service (Linux) z wyczyszczeniem poprzednich plików
az webapp deploy `
  --resource-group "<RESOURCE_GROUP>" `
  --name "<APP_SERVICE_NAME>" `
  --src-path ./publish/app.zip `
  --type zip `
  --clean true
```

---

## Weryfikacja po wdrożeniu (Smoke Check)

```powershell
pwsh scripts/deploy/verify-production.ps1 -BaseUrl "https://<TWOJA_DOMENA>" -RequireCommercialReady
```

1. `GET https://<TWOJA_DOMENA>/health` → status `200 Healthy` (`qaMode: false`, baza zdrowa) oraz `/health/ready` → `200 Healthy`.
2. `GET https://<TWOJA_DOMENA>/api/legal/info` → `isOperatorDataComplete: true`.
3. `GET https://<TWOJA_DOMENA>/home` oraz `/products` → poprawne ładowanie arkuszy DS v2, nagłówków bezpieczeństwa (HSTS + pełne CSP), obrazów i przełączenie komponentów `InteractiveAuto` bez błędów w konsoli przeglądarki.
4. `GET https://<TWOJA_DOMENA>/robots.txt` oraz `/sitemap.xml` → poprawne odpowiedzi `200 OK`.
5. Logowanie partnera pod `/Account/Login` → dostęp do `/dashboard` i nawiązanie połączenia WebSocket SignalR.
6. Podgląd strumienia logów (`Production readiness audit`) w razie diagnostyki:
   ```bash
   az webapp log tail --resource-group "<RESOURCE_GROUP>" --name "<APP_SERVICE_NAME>"
   ```

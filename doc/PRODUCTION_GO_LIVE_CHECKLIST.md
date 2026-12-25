# Checklista Go-Live (Wdrożenie produkcyjne SportRental / RentSpot)

Praktyczny przewodnik uruchomienia komercyjnego na **Azure App Service (Linux)** + **Azure Database for PostgreSQL** + **Azure Key Vault** + **Azure Blob Storage**.

> [!IMPORTANT]
> Repo jest publiczne — wszystkie nazwy zasobów poniżej są symboliczne (`<RESOURCE_GROUP>`, `<APP_SERVICE_NAME>`, `<KEY_VAULT_NAME>`, `<TWOJA_DOMENA>`). Sekrety trzymamy wyłącznie w Azure Key Vault.

---

## 1. Jakość kodu i paczka wdrożeniowa

- [ ] Pełna bramka jakości `kombajn gate` przeszła na zielono (`0` błędów, `0` pominięć, `0` `app_error`, `0` retry) dla docelowego commitu.
- [ ] Gałąź `main` jest czysta (bez plików tymczasowych) i zawiera zweryfikowany commit.
- [ ] Wykonano backup produkcyjnej bazy PostgreSQL (automatyczne migracje EF Core uruchamiają się przy starcie hosta).
- [ ] Na odtworzonej kopii przetestowano [powiązanie blokad z płatnościami](../SportRental.Infrastructure/Migrations/20261224231032_BindCheckoutAndHoldRebooking.cs) oraz [zapis rozpoczętego zwrotu](../SportRental.Infrastructure/Migrations/20261225072107_ReserveRentalRefund.cs). Po aktualizacji sprawdzono istniejące koszyki i rozpoczęte sesje płatności.
- [ ] Klient i host są wydawane razem. Wszystkie integracje przekazują [`expectedPrice`](API_DOCUMENTATION.md#zmiana-koszyka-i-rozpoczęcie-płatności). Starsze otwarte karty trzeba odświeżyć.
- [ ] Sprawdzono [migrację rozliczeń szkód](../SportRental.Infrastructure/Migrations/20261225075257_RecordDamageSettlements.cs) i widok starszego zwrotu bez dopłaty. Migracja wsteczna zatrzyma się, jeśli baza zawiera już nowe wpłaty lub zapisane potrącenia. Przy wycofaniu zachowaj te dane.
- [ ] Po [migracji danych usługi na fakturze](../SportRental.Infrastructure/Migrations/20261225085614_FreezeInvoiceRental.cs) sprawdzono ponowny eksport wcześniejszego dokumentu i nowej faktury po przedłużeniu wynajmu. Cofnięcie migracji jest blokowane po zapisaniu nowych danych usługi.
- [ ] Przed zmianą wersji uzgodniono niedokończone zwroty u operatora. Starsze instancje nie obsługują zapisanych zleceń. Przy wycofaniu najpierw sprawdź liczbę otwartych spraw zapytaniem `SELECT count(*) FROM "Rentals" WHERE "PendingRefund" IS NOT NULL` i [dokończ ich rozliczenie](adr/0008-zwroty.md#co-zrobić-po-przerwie).
- [ ] Paczka wdrożeniowa zbudowana skryptem [publish-azure-linux.ps1](../scripts/deploy/publish-azure-linux.ps1) (`-SelfContained` jeśli runtime `.NET 11` nie jest jeszcze preinstalowany na hoście App Service Linux).

---

## 2. Fail-closed fundamenty środowiska (`Production` / `Staging`)

W środowiskach chmurowych (`ASPNETCORE_ENVIRONMENT=Production` oraz `Staging`) aplikacja **celowo przerywa start (fail-closed)**, jeżeli brakuje któregokolwiek z krytycznych komponentów:

- [ ] **`KeyVault__Url`** — dostępny przez Managed Identity (RBAC `Key Vault Secrets User`; w przypadku *User-Assigned Managed Identity* ustaw także `AZURE_CLIENT_ID`); błąd połączenia przerywa start.
- [ ] **`Jwt__SigningKey`** — obecny w Key Vault (`Jwt--SigningKey`, min. 256 bitów).
- [ ] **`Storage__Provider=AzureBlob`** oraz **`Storage--AzureBlob--ConnectionString`** w Key Vault.
- [ ] **`DataProtection__KeysDirectory=/home/data/dpkeys`** oraz **`WEBSITES_ENABLE_APP_SERVICE_STORAGE=true`** — przy starcie aplikacja weryfikuje realne prawo zapisu w katalogu kluczy, aby sesje, linki PDF, kanały iCal oraz zaszyfrowane tokeny OAuth (`enc:v1:...`) nie straciły ważności po restarcie.
- [ ] App Service ma włączone **`AlwaysOn = true`**, **`HTTPS Only = true`** oraz **`WebSockets = true`**.

---

## 3. Dokumenty prawne i dane Operatora (`/terms`, `/privacy`)

Ustaw publiczne (niesekretne) zmienne w Azure App Service → *Environment variables* (szczegóły w [LEGAL_DOCUMENTS.md](setup/LEGAL_DOCUMENTS.md)):

```bash
az webapp config appsettings set \
  --resource-group "<RESOURCE_GROUP>" \
  --name "<APP_SERVICE_NAME>" \
  --settings \
    "Legal__ServiceName=RentSpot" \
    "Legal__OperatorName=<PELNA_NAZWA_FIRMY>" \
    "Legal__OperatorAddress=<ULICA_KOD_MIASTO>" \
    "Legal__OperatorNip=<10_CYFR_NIP>" \
    "Legal__OperatorKrs=<KRS_OPCJONALNIE>" \
    "Legal__OperatorEmail=kontakt@<TWOJA_DOMENA>" \
    "Legal__OperatorPhone=<TELEFON_KONTAKTOWY>" \
    "Legal__ComplaintsEmail=reklamacje@<TWOJA_DOMENA>" \
    "Legal__PrivacyEmail=rodo@<TWOJA_DOMENA>"
```

- [ ] `/api/legal/info` zwraca `"isOperatorDataComplete": true`.
- [ ] Na `/terms` i `/privacy` zniknął baner wersji roboczej; treść została zweryfikowana z prawnikiem.

---

## 4. Własna domena, płatności Stripe LIVE, SMTP, SMS i AI

Szczegółowa procedura DNS + Managed TLS znajduje się w [CUSTOM_DOMAIN_SETUP.md](setup/CUSTOM_DOMAIN_SETUP.md).

- [ ] Podpięta domena docelowa z certyfikatem TLS oraz ustawione:
  - `App__PublicBaseUrl=https://<TWOJA_DOMENA>`
  - `App__CanonicalHost=<TWOJA_DOMENA>`
  - `App__AllowedPublicHosts=<TWOJA_DOMENA>`
- [ ] **Stripe LIVE:** w Key Vault podmienione `Stripe--SecretKey` (`sk_live_...`), `Stripe--PublishableKey` (`pk_live_...`) i `Stripe--WebhookSecret` (webhook na `https://<TWOJA_DOMENA>/api/payments/webhook` dla `checkout.session.completed`, `checkout.session.async_payment_succeeded`, `checkout.session.async_payment_failed`), aktywne metody **Cards + BLIK + Przelewy24** dla `PLN`.
- [ ] **Usunięte stare nadpisania `Stripe--SuccessUrl` / `Stripe--CancelUrl` z Key Vault**, jeśli wskazywały na tymczasowy host `*.azurewebsites.net` (aplikacja wyznacza je automatycznie z `App:PublicBaseUrl` / `App:AllowedPublicHosts`; audyt startowy ostrzeże o rozbieżności hosta).
- [ ] **SMTP (`Email--Smtp--*`)**: włączony (`Enabled=true`), domena nadawcy z rekordami **SPF, DKIM i DMARC**.
- [ ] **SMS (`Sms:Provider=SmsApi`)**: aktywny token `smsApi--authToken`, zweryfikowane pole nadawcy oraz callback `https://<TWOJA_DOMENA>/api/sms/callback`.
- [ ] **Google OAuth / Calendar (jeśli używane)**: dodane `https://<TWOJA_DOMENA>/signin-google` i `https://<TWOJA_DOMENA>/api/google-calendar/callback`.

---

## 5. Observability, alerty i ograniczenia skalowania

- [ ] **Log startowy `Production readiness audit`**: po wdrożeniu sprawdź w `az webapp log tail`, że `CommercialReady=True` i nie ma ostrzeżeń (`Warning`).
- [ ] **Telemetria i alerty:** podłącz `OTEL_EXPORTER_OTLP_ENDPOINT` (binaria hosta zawierają natywny `OpenTelemetry.Exporter.OpenTelemetryProtocol`) oraz skonfiguruj w Azure Monitor alerty na:
  - odpowiedzi HTTP `5xx` (> 0 w oknie 5 min),
  - test dostępności (*Availability Test*) co 5 min na `https://<TWOJA_DOMENA>/health`,
  - zajętość dysku i CPU bazy Azure Database for PostgreSQL.
- [ ] **Skalowanie poziome (>1 instancja) i bezpośredni PostgreSQL:** zadania w tle (`RentalReminderService`, `ReviewRequestService`, `ExpiredHoldsCleaner`, `DemoTenantCleanupService`, `KsefStatusPollingService`) chronione są sesyjnymi blokadami doradczymi PostgreSQL (`pg_try_advisory_lock`) na dedykowanych połączeniach (`Pooling=false;KeepAlive=30`), a główna pula `NpgsqlDataSource` wymusza `KeepAlive=30` i `ConnectionIdleLifetime=180` (odporność na 4-minutowy timeout Azure Firewall). Wymagane jest bezpośrednie połączenie z PostgreSQL (port `5432`, bez trybu *transaction pooling* w PgBouncer). Przy docelowym scale-out >1 instancji dla ruchu WebSocket SignalR / Blazor Server wymagane jest włączenie *ARR Affinity* lub dodanie backplane Azure SignalR / Redis.
- [ ] **KSeF 2.0 (B2B/B2C):** pełna integracja API KSeF 2.0 (`v2.10.0`, sesje interaktywne FA(3), szyfrowanie RSA-OAEP-SHA256 + AES-256-CBC, niezmienne snapshoty sprzedawcy i nabywcy, archiwizacja UPO XML w magazynie prywatnym, polling w tle `KsefStatusPollingService` oraz eksport FA(3) XML i CSV). Po uruchomieniu produkcji każda wypożyczalnia może samodzielnie wpiąć swój token KSeF w `/admin/company-settings` (środowisko `Test` / `Demo` / `Production`, szyfrowanie `enc:v1:...` w DataProtection).
- [ ] **Sprzątanie starych zasobów:** wyłącz/usuń wycofane instancje testowe oraz nieużywane sekrety w Key Vault.

---

## 6. Automatyczna weryfikacja po wdrożeniu

```powershell
pwsh scripts/deploy/verify-production.ps1 `
  -BaseUrl "https://<TWOJA_DOMENA>" `
  -RedirectFromHosts "www.<TWOJA_DOMENA>","<APP_SERVICE_NAME>.azurewebsites.net" `
  -RequireCommercialReady
```

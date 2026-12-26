# SportRental (RentSpot) — Roadmapa produktu i architektury

## Aktualny stan platformy (grudzień 2026)

- **Zunifikowany host (`.NET 11` Blazor Web App — `SportRental.Admin`):** pojedynczy proces obsługuje strony `Static SSR`, publiczny marketplace w trybie `InteractiveAuto` (`SportRental.Client`), panel partnera w trybie `InteractiveServer` (`/dashboard`, `/admin/*`), huby SignalR (`/hubs/rentals`), wbudowane REST API (`/api/*`), natywną kompresję **Zstandard (`zstd`)** + Brotli/Gzip, dekompresję żądań oraz `System.Threading.Lock`.
- **System projektowy RentSpot DS v2:** Coral `#C83645` + Deep Navy `#1B2350`, `MudBlazor 9.14.0` + `CodeBeam.MudBlazor.Extensions 9.14.0` + `Heron.MudCalendar 4.1.0` (100% self-hosted fontów i ikon, zero zewnętrznych CDN), pełny tryb jasny i ciemny, responsywne widoki mobilne (`320px` reflow + `390×844` bez poziomego przepełnienia) oraz zweryfikowana dostępność **WCAG 2.1 AA** (`@axe-core/playwright`).
- **Wielodostępność i bezpieczeństwo (OWASP ASVS L2):** fail-closed `ApplicationDbContext` (`RequireTenant` na `29` encjach tenantowych, w tym `KsefConfig`), sekrety w **Azure Key Vault** (`DefaultAzureCredential`, fail-closed w `Production`/`Staging`), twardy nagłówek `Content-Security-Policy`, ochrona anty-CSRF i `ForwardedHeaders`, limity zapytań (`api`, `auth`, `session`, `ai`), odizolowane prywatne dokumenty PDF i UPO XML (`/api/private-files/{token}`, `/api/invoices/{id}/ksef-upo` / 10-minutowe tokeny SAS), szyfrowane tokeny OAuth i KSeF (`enc:v1:...`), gotowość pod własną domenę (`App:PublicBaseUrl`, `App:CanonicalHost` `301`, `App:AllowedPublicHosts`) oraz kody kreskowe **Code 128** (kody QR wyłączone w UI).
- **Finanse, KSeF 2.0 (FA(3) + UPO) i integracje:** **Stripe** Checkout Sessions (`card` + `BLIK` + `Przelewy24` dla `PLN` z automatycznym fallbackiem `["card"]`, obsługa asynchronicznych rozliczeń `checkout.session.async_payment_succeeded` i podpisów HMAC na nowych wersjach API `2025-09-30.clover`), opcjonalny routing **Stripe Connect Express** per wypożyczalnia (`TransferData` + `ApplicationFeeAmount` + `ReverseTransfer`), wywołania HTTP poza transakcjami `Serializable` z automatycznym retry `PostgresSerializationRetry` (`40001`/`40P01`), faktury VAT B2B/B2C z niezmiennym snapshotem sprzedawcy i nabywcy (`QuestPDF` + pełna integracja **API KSeF 2.0 (`v2.10.0`)** z szyfrowaniem RSA-OAEP-SHA256/AES-256-CBC, wysyłką online, pobieraniem **UPO XML** i pollingiem `KsefStatusPollingService` zweryfikowana na żywo na piaskownicy MF `api-test.ksef.mf.gov.pl/v2` + eksport **KSeF FA(3) XML** i rejestr sprzedaży CSV z UTF-8 BOM), spójne KPI finansowe (`DashboardMetricsService` 1:1 z `Payments.razor` przez `RentalGuards`), podpisane i odwoływalne kanały **iCal (`.ics`, RFC 5545)**, sezonowe reguły cenowe (`PriceRule`), kody rabatowe (`DiscountCode`), karty podarunkowe (`Voucher`) z księgą sald, powiadomienia SMTP (`MailKit`) i SMS (`SMSAPI.pl` / `SerwerSMS`) z twardą blokadą wyjścia w piaskownicy `Tenant.IsDemo` oraz synchronizacja **Google Calendar OAuth2**.
- **AI i bramka jakości (`Ziarno` + `Kombajn`):** asystent czatu, strukturalnej ekstrakcji `ExtractAsync<T>` i głosu WebRTC Realtime (`gpt-6.1-sol-eu` / `gpt-6-luna-eu`) z kontekstem ekranu `<ZiarnoPageContext>` na 100% widoków admina, per-tenant polityką zapisu (`AiWriteMode.Suggest` z weryfikacją SHA-256 propozycji vs `AutoExecute`), wieloinstancyjnymi budżetami USD w PostgreSQL (`ziarno_usage`, strefa `Europe/Warsaw`, anonimizacja RODO `AnonymizeUserAsync`) oraz deterministyczną bramką jakości **Kombajn** ([zestawy testów](TESTING_GUIDE.md#zestawy) w xUnit, bUnit, PostgreSQL 17 i Playwright E2E z axe-core).

> [!NOTE]
> CI/CD w GitHub Actions oraz konteneryzacja produkcyjna są świadomie poza zakresem — weryfikacja przed wdrożeniem wykonywana jest przez rygorystyczną bramkę `kombajn gate` (`0` błędów, `0` pominięć, `0` `app_error`), a publikacja na **Azure App Service (Linux)** odbywa się z czystego lokalnego `main`.

---

## Zrealizowane kamienie milowe (2025–2026)

### Architektura, dane i bezpieczeństwo
1. Migracja całego rozwiązania (`6` projektów w `SportRentalHybrid.sln`) na **`.NET 11` (`net11.0`)**, EF Core `10.0.16`, Npgsql `10.0.2` i `MudBlazor 9.14.0`.
2. Konsolidacja frontendu i backendu w natywny **Blazor Web App** (`Static SSR` + `InteractiveAuto` + `InteractiveServer`) z usunięciem historycznych mikroserwisów `SportRental.Api`, `MediaStorage` i `Backend`.
3. Wdrożenie `RentalLifecycleService` oraz `PostgresSerializationRetry` (`IsolationLevel.Serializable` + exponential backoff na `40001`/`40P01`) eliminującego overbooking bez trzymania transakcji DB na zewnętrznym I/O.
4. Pełny dziennik audytowy (`IAuditLogger` → `AuditLogs`), limity zapytań `UseRateLimiter` za reverse proxy, twarda izolacja piaskownicy demonstracyjnej (`/Account/Demo`) oraz wsparcie domeny kanonicznej (`App:CanonicalHost`).

### Dostępność i termin wynajmu

- Katalog podaje cenę sezonową i liczbę wolnych sztuk na konkretny termin po sprawdzeniu grafiku punktu.
- Link do oferty zachowuje filtry wyszukiwarki. Przy zmianie terminu lub ilości w koszyku wcześniejsza rezerwacja pozostaje ważna w razie odmowy.
- [ADR-0006](adr/0006-availability-and-checkout.md) opisuje przypisanie blokad do sesji płatności i obsługę równoczesnych zmian.

### Sprzedaż, dokumenty księgowe i operacje wypożyczalni
1. Wielotenantowy koszyk, blokady `ReservationHold`, sesje gościa (`/guest-access`), płatności **Stripe** (`card`, `BLIK`, `Przelewy24`) oraz opcjonalny split płatności **Stripe Connect Express**.
2. Faktury VAT B2B/B2C z niezmiennym snapshotem danych nabywcy, eksport ustrukturyzowany **KSeF FA(3) XML** (`1-0E`) oraz okresowy eksport CSV (UTF-8 BOM) dla biur rachunkowych.
3. Harmonogram w oparciu o `Heron.MudCalendar` z podpisanym, odwoływalnym kanałem subskrypcji **iCal (`.ics`, RFC 5545)** oraz dwukierunkową integracją **Google Calendar OAuth2**.
4. Integracja ekosystemu **Ziarno `0.1.0-eduedu.55`** (paczki przypięte SHA-256, budżety PostgreSQL w `Europe/Warsaw`, ochrona `UntrustedData<T>`) oraz pełnej bramki **Kombajn**.

---

## Plan rozwoju (kolejne etapy)

### Etap A — Skalowanie operacyjne i bezpośrednia bramka KSeF API
- [x] Bezpośrednia wysyłka sesyjna faktur FA(3) do API Ministerstwa Finansów (KSeF 2.0, `v2.10.0`) z szyfrowaniem tokenów per-tenant, niezmiennym snapshotem sprzedawcy, odbiorem UPO XML i pollingiem w tle (`KsefStatusPollingService`), zweryfikowana na żywo na piaskownicy MF (`api-test.ksef.mf.gov.pl/v2`).
- [ ] Integracja CDN przed kontenerem publicznych wariantów zdjęć (`w400`/`w800`/`w1280`) w Azure Blob Storage.
- [ ] Rozszerzone pulpity SLO i alerty anomalii kosztowych/ruchowych w Azure Monitor.

### Etap B — Rozszerzenia międzynarodowe i aplikacja terenowa PWA
- [ ] Wielojęzyczność interfejsu sklepu (PL / EN / DE / CS dla kurortów górskich i nadmorskich).
- [ ] Tryb offline-first PWA dla wydawki przystaniowej/stokowej ze skanowaniem kodów kreskowych **Code 128**.

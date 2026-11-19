# Przewodnik testowania i weryfikacji — SportRental (RentSpot)

Kompletny przewodnik po strategii testów bez mockowania bazy danych, testach komponentów bUnit, pakiecie Playwright E2E z kontrolą WCAG 2.1 AA oraz deterministycznej bramce jakości **Kombajn**.

---

## Zasady nadrzędne

1. **Zero mockowania bazy i potoku HTTP w testach integracyjnych:** Testy domenowe, księgowe, wielodostępności, płatności i bezpieczeństwa uruchamiamy na **prawdziwym PostgreSQL 17** (`PostgresFixture` z klonem bazy szablonowej lub `Testcontainers.PostgreSql`) oraz prawdziwym potoku `WebApplicationFactory<Program>` / `LoopbackSmtpServer`.
2. **Ścisła bramka jakości (`kombajn gate`):** W bramce niedozwolone są: pomijanie testów w locie (`testInfo.skip`), ponowienia (`retries: 0`), testy niestabilne (`flaky`), wyjątki aplikacji (`app_error`), próby połączeń zewnętrznych (`egress_attempt`) ani rozbieżność z katalogami wymaganych przypadków (`scripts/qa/*-required.txt`).
3. **Syntetyczne dane testowe:** Testy korzystają wyłącznie z deterministycznych danych syntetycznych (np. wypożyczalnie demonstracyjne tworzone przez `/Account/Demo`, domeny `.test`). Nigdy nie uruchamiamy testów automatycznych przeciwko środowisku produkcyjnemu.

---

## Przegląd zestawów testowych (`1040` wymagane przypadki w bramce)

| Zestaw | Lokalizacja | Katalog wymaganych przypadków | Zakres |
|---|---|---|---|
| **Client (bUnit + kontrakty)** | `SportRental.Client.Tests` | `scripts/qa/client-required.txt` (`140`) | Komponenty `InteractiveAuto`, bezszumowa hydracja sesji (`PersistentComponentState` + `GET /api/auth/status`), walidacja polskiego NIP (`PolishNipValidator`), brak migania SSR na `/profile` i `/cart`, debounce w `PhoneInput`, przełącznik motywu (`ClientThemeService`), suwaki ocen (w tym jawna ocena `0/10` per sprzęt), odpowiedzi właściciela na opinie (`OwnerReply`), rozbicie rabatów i kart podarunkowych w szczegółach zamówienia, koszyk, nawigacja, filtry statusów wypożyczeń, autouzupełnianie kontaktu, regresja Design Systemu v2 i dostępności WCAG AA. |
| **Admin / API / Postgres** | `SportRental.Admin.Tests` | `scripts/qa/admin-required.txt` (`798`) | Izolacja `RequireTenant` i 100% filtrów `HasQueryFilter` (`0` ostrzeżeń EF Core `10622` oraz `0` ostrzeżeń `10103`), `ServerClientHttpHandler` (ukrywanie notatek CRM), spójny cennik sezonowy (`PriceCalculator` / `PriceRules`), potrącenia szkód z kaucji w `ReturnEquipmentDialog`, walidacja limitów znaków klienta (`CustomerEditDialog`), transakcyjne RODO eksport i usuwanie konta z blokadą otwartych wynajmów (`DownloadPersonalData` / `DeletePersonalData`), współbieżne blokady i `40001`, dedykowane blokady doradcze PostgreSQL (`PostgresAdvisoryJobLock`), `RentalLifecycleService`, atomowa numeracja faktur VAT z zamrożonym snapshotem sprzedawcy i nabywcy B2B/B2C, pełny protokół **API KSeF 2.0 (`v2.10.0`)** na serwerze pętli zwrotnej (RSA-OAEP-SHA256, AES-256-CBC, atomowy claim, obsługa duplikatów `440`, polling i samonaprawa UPO XML, blokada demo fail-closed) + eksport KSeF FA(3) XML i CSV, natywna kompresja **`.NET 11` Zstandard (`zstd`)** z ochroną BREACH, deklaratywna persystencja `[PersistentState]`, skonsolidowana oś dnia i spójność KPI `DashboardMetricsService` i `Payments.razor` (`DepositPaid`, `Refunded`, `DamageCharge`), fail-closed `KeyVault`/`DataProtection`, `ProductionReadinessAudit`, etykiety Code 128, XSS guard AST, `MudBlazor 9.14`, podpisany kanał iCal `.ics`, BLIK/P24 + Stripe Connect Express, domena kanoniczna `301`, `PublicRepositoryHygieneAndDocsIntegrityTests`, `Ziarno 0.1.0-eduedu.55` + `Kombajn 0.1.0-dev.560` oraz wysyłka SMTP na serwerze pętli zwrotnej. |
| **Playwright E2E + WCAG AA** | `tests/e2e` | `scripts/qa/e2e-required.txt` (`102`) | Pełny przepływ od utworzenia wypożyczalni demo (`/Account/Demo`), wydania i zwrotu sprzętu (w tym ze szkodą i rozliczeniem kaucji), wyszukiwania umów `UM/RRRR/...`, płatności w Dark Mode, publicznych odpowiedzi właściciela na opinie, faktury B2B/B2C, karty konfiguracji **KSeF 2.0** z blokadą demo (`expectRefusal('ksef.demo.forbidden')`) i kompresji **`.NET 11` Zstandard (`zstd`)**, kodów rabatowych, kart podarunkowych, cennika (`MudComboBox`), próbnika `MudColorPicker`, kalendarza `Heron.MudCalendar`, iCal `.ics`, KSeF/CSV i budżetów AI, po pełną ścieżkę zakupową klienta z fakturą na firmę (NIP) bez błędów `401`, weryfikację poczty w `mail = "sink"`, wyrocznię SQL `<klon>_ro`, `KombajnWasmReady` (R15), tryb ciemny, widoki mobilne (`iPhone 14` + Reflow `320px` — `0` overflow) oraz ścisły audyt `@axe-core/playwright` (WCAG 2.1 A/AA). |

---

## 1. Uruchamianie testów xUnit i bUnit

```bash
# Zestaw kliencki (bUnit + xUnit)
dotnet test SportRental.Client.Tests -c Release

# Pełny zestaw serwerowy/integracyjny (z wyłączeniem testów wymagających zewnętrznych kont chmurowych)
export SR_TEST_DB="Host=127.0.0.1;Port=5432;Database=sportrental_test;Username=postgres;Password=<HASLO>"
dotnet test SportRental.Admin.Tests -c Release \
  --filter "Category!=RequiresLiveServices&Category!=RequiresLiveDb"
```

> [!NOTE]
> Jeśli zmienna `SR_TEST_DB` nie jest ustawiona, `PostgresFixture` automatycznie uruchamia izolowany kontener PostgreSQL przez `Testcontainers.PostgreSql` (gdy dostępny jest daemon kontenerów). Na serwerze z bramką Kombajn baza jest klonowana z szablonu zdefiniowanego w `scripts/qa/baza.toml`.

### Testy z zewnętrznymi usługami (`Category=RequiresLiveServices`)
Testy łączące się z rzeczywistym Azure Blob Storage, SMSAPI.pl lub zewnętrznym serwerem SMTP posiadają atrybut `[Trait("Category", "RequiresLiveServices")]` i są jawnie zadeklarowane z uzasadnieniem w `[[suites.admin.exclude]]` w pliku `kombajn.toml`. Do ich ręcznego uruchomienia ustaw odpowiednie zmienne środowiskowe (np. `SR_TEST_GMAIL_APP_PASSWORD`) i wywołaj:
```bash
dotnet test SportRental.Admin.Tests -c Release --filter "Category=RequiresLiveServices"
```

---

## 2. Testy E2E Playwright (`tests/e2e`) i protokół `fixture_protocol = 2`

Wszystkie specyfikacje w `tests/e2e/specs/*.spec.ts` importują narzędzia z wygenerowanej kopii `tests/e2e/kombajn-fixture.mjs` (zarządzanej wyłącznie przez `kombajn sync`), a nie bezpośrednio z `@playwright/test`:

```ts
import { test, expect, act, interactive, settle } from '../kombajn-fixture.mjs';
```

Kluczowe reguły w testach E2E:
- **Zakaz `waitForTimeout` i `networkidle`:** Po `page.goto(...)` lub `page.reload()` używamy `await interactive(page)` (współpracującego z komponentami `<KombajnReady />` oraz `<KombajnWasmReady />`), a wokół interakcji w obwodzie Blazor używamy `await act(page, () => ...)`.
- **Tryb offline dla mapy:** W środowisku testowym ustawiane jest `Kombajn:OfflineMapTiles = "true"` (`window.__rsOfflineTiles = true`), dzięki czemu Leaflet ładuje lokalny kafelek `/images/map-tile-offline.svg` i pomija zewnętrzne zapytania do OpenStreetMap / Nominatim (`0` `egress_attempt`).
- **Aktualizacja katalogu przypadków:** Każde dodanie lub zmiana tytułu testu wymaga jednoczesnej aktualizacji `scripts/qa/e2e-required.txt` (lub `admin-required.txt` / `client-required.txt`) w tym samym commicie.

Lokalne uruchomienie przeciwko działającej instancji `SportRental.Admin` (`http://127.0.0.1:5001`):
```bash
cd tests/e2e
npm ci
E2E_BASE_URL="http://127.0.0.1:5001" npx playwright test --config playwright.config.ts --project chromium
```

---

## 3. Pełna bramka jakości Kombajn (`kombajn gate`)

Bramka buduje publikację z zapisanym pochodzeniem źródeł (`provenance`), klonuje bazę PostgreSQL z szablonu, uruchamia izolowaną instancję `SportRental.dll`, wykonuje kolejno zestawy `client`, `admin` oraz `e2e`, weryfikuje brak błędów aplikacji w `/kombajn/qa/errors`, brak prób wyjścia do sieci zewnętrznej i wystawia raport:

```bash
# 1. Sprawdzenie zgodności plików zarządzanych przez Kombajn
kombajn sync --app . --check

# 2. Publikacja z zapisem pochodzenia (provenance)
PUB=/tmp/sportrental-pub-$(date -u +%Y%m%d%H%M%S)
kombajn provenance record --manifest kombajn.toml --publish "$PUB" -- \
  dotnet publish SportRental.Admin/SportRental.Admin.csproj \
    -c Release -r linux-x64 --self-contained false -o "$PUB" \
    -m:4 -nodeReuse:false -p:UseSharedCompilation=false

# 3. Uruchomienie pełnej bramki (kod wyjścia 0 = pass)
kombajn gate --manifest kombajn.toml --publish "$PUB"
```

---

## 4. Ręczne testowanie płatności Stripe (tryb testowy)

1. Uruchom aplikację w jednym terminalu:
   ```bash
   dotnet run --project SportRental.Admin --urls "http://localhost:5001"
   ```
2. W drugim terminalu przekieruj webhooki Stripe CLI do lokalnego endpointu:
   ```bash
   stripe listen --forward-to http://localhost:5001/api/payments/webhook
   ```
   Skopiuj wyświetlony sekret podpisu webhooka do `dotnet user-secrets set "Stripe:WebhookSecret" "<STRIPE_WEBHOOK_SECRET>"` i zrestartuj `SportRental.Admin`.
3. Otwórz `http://localhost:5001/products`, dodaj sprzęt do koszyka, przejdź do `/checkout` i użyj karty testowej Stripe (`4242 4242 4242 4242`, dowolna przyszła data ważności i dowolny kod CVC). Po opłaceniu webhook zaktualizuje `MarketplaceOrder` oraz `Rental`, wygeneruje prywatną umowę PDF i przekieruje na `/checkout/success`.

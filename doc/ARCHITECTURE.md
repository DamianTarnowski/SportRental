# Architektura systemu SportRental (RentSpot)

Wielotenantowa platforma SaaS dla wypożyczalni sprzętu sportowego i rekreacyjnego na rynku polskim. Jedno wdrożenie obsługuje wiele wypożyczalni (`Tenant`), z twardą izolacją danych w bazie PostgreSQL i spójnym systemem projektowym **RentSpot Design System v2** (Coral `#C83645` + Deep Navy `#1B2350`, pełna dostępność WCAG 2.1 AA w trybie jasnym i ciemnym). Formalne zapisy kluczowych decyzji projektowych znajdują się w katalogu [**Architecture Decision Records (`doc/adr/`)**](adr/README.md).

---

## Stos technologiczny (stan produkcyjny)

- **Runtime i kompilacja:** `.NET 11` (`net11.0`), `LangVersion=latest` (`Directory.Build.props`), Central Package Management (`Directory.Packages.props`) z plikami blokad NuGet (`packages.lock.json`) oraz weryfikacją SHA-256 lokalnego feedu `Ziarno` (`nuget/pakiety.props`).
- **Frontend — zunifikowany Blazor Web App (`SportRental.Admin` jako jedyny host HTTP):**
  - **Static SSR** dla stron publicznych, prawnych i formularzy ASP.NET Core Identity (`/`, `/home`, `/terms`, `/privacy`, `/checkout/cancel`, `/not-found`, `/Error`, `/Account/*`).
  - **`InteractiveAuto` (Server + WebAssembly)** dla publicznego marketplace'u i konta klienta (`SportRental.Client`: `/products`, `/products/{id}`, `/cart`, `/checkout`, `/checkout/success`, `/my-rentals`, `/my-rentals/{id}`, `/profile`, `/reviews`, `/map`, `/contact`, `/select-tenant`, `/guest-access`, `/login`, `/register` oraz komponenty nawigacji `HomeNavigation`, `ClientShellNavigation`, `ClientOwnerBanner`).
  - **`InteractiveServer`** dla panelu administracyjnego wypożyczalni (`/dashboard`, `/admin/*`).
  - **UI:** **MudBlazor `9.14.0`** + `CodeBeam.MudBlazor.Extensions` `9.14.0` (`MudComboBox`, `MudLoadingButton`, `MudChipField`) + `Heron.MudCalendar` `4.1.0` + `MudBlazor.Translations` `3.7.0` + `MudBlazor.FontIcons.MaterialSymbols` `1.5.0` + TailwindCSS + własne arkusze DS v2 (`ds/styles.css`, `ds/overrides.css`, `ds/client-overrides.css`, `modern-ui.css`, `admin-theme.css`, `auth.css`) oraz lokalnie hostowane biblioteki JS/CSS (`leaflet@1.9.4`, `croppie@2.6.5`, fonty `Outfit`, `IBM Plex Mono`, `MaterialSymbols` — zero zależności od zewnętrznych CDN).
- **Warstwa danych:** **EF Core `10.0.16`** + **Npgsql `10.0.2`** / **`Npgsql.EntityFrameworkCore.PostgreSQL` `10.0.1`** na bazie **PostgreSQL**. `ApplicationDbContext` działa w trybie fail-closed (`RequireTenant` lub jawne `EnableSystemCrossTenantAccess` dla procesów systemowych).
- **AI i bramka jakości:**
  - **`Ziarno 0.1.0-eduedu.55`** (`Ziarno`, `Ziarno.OpenAI`, `Ziarno.Usage.PostgreSql`, `Ziarno.Generators`, `Ziarno.Blazor`, `Ziarno.Tokenizers`, `Ziarno.Realtime.AspNetCore` — 12 pakietów dostarczonych przez projekt Ziarno i zapisanych w [ziarno-packages](../ziarno-packages/README.md) z kontrolą SHA-256 w [nuget/pakiety.props](../nuget/pakiety.props)) — czat asystenta z 26 narzędziami (`Toolbox` + `[ZiarnoTool]` + `UntrustedData`), typowana ekstrakcja `ExtractAsync<T>` dla opisów produktów, wieloinstancyjny ledger i budżety kosztów w PostgreSQL (`ziarno_usage` w strefie `Europe/Warsaw`, `ModelTransportAttempts`, anonimizacja RODO `AnonymizeUserAsync`), kontekst strony `<ZiarnoPageContext>` na 100% widoków panelu partnera, polska fleksja `Ziarno.Polish` oraz głosowy Realtime API na modelach `gpt-6.1-sol-eu` / `gpt-6-luna-eu` (bez niestandardowego `temperature`), z per-tenant trybem zapisu (`AiWriteMode.Suggest` vs `AutoExecute`) i pełnym śladem w `IAuditLogger`.
  - **`Kombajn 0.1.0-dev.560.gcefe707`** (`Kombajn.AspNetCore`, `Kombajn.EntityFrameworkCore`, `Kombajn.Blazor`, `Kombajn.Blazor.WebAssembly`, `Kombajn.AI` spięte przez `KombajnAiUsageBridge`) — rejestr błędów i oczekiwanych odmów (`ReportRefusal`), strażnik modeli AI (z natywną obsługą `ModelTransportAttempts`), odbiornik poczty przebiegu (`mail = "sink"`), wyrocznia SQL `<klon>_ro`, weryfikacja migracji (`[database.upgrade]`), znaczniki gotowości (`KombajnReady` / `KombajnWasmReady`) oraz deterministyczna bramka jakości (`kombajn.toml`).
- **Integracje i media:** Stripe.net `49.0.0` (Checkout Sessions z obsługą `card`, `blik` i `p24` dla `PLN`, opcjonalnym routingiem Stripe Connect Express per tenant `TransferData` + `ApplicationFeeAmount`, PaymentIntents oraz zwrotami poza transakcjami DB), Druk `0.2.0-preview.3` (PDF/A-2b: umowy najmu, arkusze etykiet i faktury VAT B2B/B2C z niezmiennym snapshotem sprzedawcy i nabywcy, numerem KSeF i osadzonymi fontami `Outfit` + pełna integracja **API KSeF 2.0 (`v2.10.0`)** z szyfrowaniem RSA-OAEP-SHA256/AES-256-CBC, wysyłką online, prywatnym archiwum UPO XML i pollingiem `KsefStatusPollingService` + eksport KSeF FA(3) XML i rejestru CSV), podpisany kanał kalendarza iCal `.ics` (RFC 5545), MailKit `4.16.0` (SMTP `multipart/alternative`), SMSAPI.pl `2.2.1`, Azure Key Vault (`DefaultAzureCredential`, fail-closed w `Production`/`Staging`), Azure Blob Storage (`12.25.1`) z lokalnym odpowiednikiem `AppDataFileStorage`, `Kadr` `0.1.0-preview.6` (warianty obrazów `w400`/`w800`/`w1280` i loga), `Skan` `0.1.0-preview.2` (odczyt PDF, plików Office i CSV) i `Takt` `0.1.0-preview.6` (odczyt nagrań) z katalogu `own-packages/` oraz `Druk.Images` (podgląd kodów Code 128; kody QR są wyłączone w UI ze względów bezpieczeństwa). Host włącza natywną kompresję `.NET 11` **Zstandard (`zstd`)** (z wyłączeniem ścieżek auth/sekretów przed atakiem BREACH), `AddRequestDecompression`, `System.Threading.Lock` oraz `Npgsql` `KeepAlive=30` / `ConnectionIdleLifetime=180`.

---

## Układ rozwiązania (`SportRentalHybrid.sln`)

Rozwiązanie zawiera dokładnie **6 projektów**:

| Projekt | Rola w architekturze |
|---|---|
| `SportRental.Admin` (`AssemblyName: SportRental`) | Zunifikowany host **Blazor Web App**: serwuje strony Static SSR, widoki `InteractiveServer` panelu partnera, widoki `InteractiveAuto` z `SportRental.Client`, **wbudowane REST API (`/api/*`)**, huby SignalR (`/hubs/rentals`), dynamiczne `/sitemap.xml` oraz podpisane pobieranie prywatnych plików (`/api/private-files/{token}`). Nie istnieje osobny proces API ani mikroserwis plików. |
| `SportRental.Client` | Komponenty, strony, układy i serwisy klienckie marketplace'u renderowane w trybie `InteractiveAuto` (z pełną parzystością DI na serwerze przez `ServerClientHttpHandler` i w przeglądarce WASM przez `BrowserCredentialsHandler` / `window.srBrowserFetch`). |
| `SportRental.Infrastructure` | `ApplicationDbContext`, encje domenowe, strażniki izolacji tenantów (`ITenantProvider`, globalne `HasQueryFilter`), migracje EF Core. |
| `SportRental.Shared` | Współdzielone kontrakty DTO, walidatory, metadane dokumentów prawnych, formatowanie walut/dat oraz reużywalne komponenty Razor. |
| `SportRental.Admin.Tests` | Testy jednostkowe, komponentowe (bUnit) i integracyjne xUnit na prawdziwym PostgreSQL 17 dla hosta, API, `Ziarno`, `Kombajn`, PDF/faktur B2B/B2C, pełnego klienta **KSeF 2.0 (`v2.10.0`)** i walidacji XSD **KSeF FA(3) 1-0E**, natywnej kompresji `.NET 11` Zstandard, spójności KPI i osi dnia `DashboardMetricsService`, arkuszy etykiet Code 128 (`Outfit`), iCal, cennika sezonowego (`PriceRules`), RODO, płatności Stripe (`2025-09-30.clover` + async P24), domen kanonicznych, higieny publicznego repozytorium i wielodostępności ([zakres bramki](TESTING_GUIDE.md#zestawy)). |
| `SportRental.Client.Tests` | Testy komponentów bUnit oraz kontraktów klienckich ([zakres bramki](TESTING_GUIDE.md#zestawy)). |

> [!NOTE]
> `SportRental.DbTool/` to samodzielny, wyłącznie odczytowy inspektor CLI PostgreSQL poza `.sln`, a testy przeglądarkowe E2E znajdują się w `tests/e2e` (TypeScript Playwright). Wycofane projekty `SportRental.Api`, `MediaStorage` i `Backend` zostały trwale usunięte.

---

## Przepływ żądań i warstwy

```mermaid
flowchart LR
    subgraph Browser["Przeglądarka użytkownika"]
        SSR["Static SSR (Landing, Prawa, Identity)"]
        Auto["InteractiveAuto (SportRental.Client — Marketplace)"]
        ServerUI["InteractiveServer (Panel Partnera /admin/*)"]
    end

    subgraph Host["SportRental.Admin (Zunifikowany host .NET 11)"]
        API["Minimal API (/api/*) + Rate Limiting"]
        Lifecycle["RentalLifecycleService + InvoiceService"]
        AI["Ziarno AI + WriteToolService + Kombajn"]
        Hub["RentalNotificationHub (SignalR)"]
        Workers["Zadania w tle (Przypomnienia, Opinie, Holdy, Demo TTL)"]
    end

    subgraph Storage["Dane i pliki"]
        PG[("PostgreSQL 17<br/>EF Core 10.0.16")]
        Files["Azure Blob Storage /<br/>AppDataFileStorage (_private)"]
        KV["Azure Key Vault"]
    end

    subgraph External["Usługi zewnętrzne"]
        Stripe["Stripe Checkout & Refunds"]
        SMTP["MailKit SMTP"]
        SMS["SMSAPI.pl"]
        GCal["Google Calendar OAuth2"]
    end

    SSR --> Host
    Auto -->|HTTP /api/* + X-Tenant-Id| API
    ServerUI -->|SignalR Circuit| Host
    ServerUI <--> Hub
    Host --> Lifecycle
    Host --> AI
    Workers --> Lifecycle
    Host --> PG
    Host --> Files
    Host --> KV
    Lifecycle --> Stripe
    Host --> SMTP
    Host --> SMS
    Host --> GCal
```

---

## Od katalogu do punktu odbioru

Klient, który wybiera termin i przechodzi z listy na mapę, powinien widzieć tę samą ofertę. Oba widoki odczytują [ten sam zestaw parametrów](../SportRental.Client/Pages/CatalogPageBase.cs). Publiczne odnośniki zachowują daty i filtry. Po wybraniu konkretnego punktu katalog wraca do pierwszej strony jego wyników. Pozycja urządzenia i promień na mapie pozostają poza odnośnikiem.

- **Pierwsze wejście.** Serwer renderuje wyniki i przekazuje stan komponentowi interaktywnemu. Czytelnik może przejść do karty produktu lub pełnej oferty wypożyczalni, zanim uruchomi się interaktywna mapa.
- **Nawigacja Blazora.** Przy żądaniu HTML z parametrem `blazor-enhanced-nav=on` serwer renderuje stan ładowania listy lub mapy. Interaktywny widok pobiera wyniki jeden raz z API. Poprzedni widok pomija parametry nowej strony. Dzięki temu zmiana filtra nie powoduje drugiego odczytu tych samych stanów magazynowych w czasie renderowania HTML.
- **Baza.** [Wspólne zapytanie](../SportRental.Admin/Api/Endpoints.ProductSelection.cs) sprawdza widoczność, filtry, godziny pracy i rezerwacje. [Mapa](../SportRental.Admin/Api/Endpoints.CatalogMap.cs) grupuje dopasowane pozycje przed podziałem na strony. Używa tych samych reguł sezonowych co sortowanie listy. Koszt terminu nie obejmuje kaucji ani indywidualnych rabatów.
- **Przeglądarka.** [Warstwa Leaflet](../SportRental.Client/wwwroot/js/pickup-map.js) grupuje sąsiadujące znaczniki przy zmianie przybliżenia. Spóźniona odpowiedź starszego widoku nie może wyczyścić nowej mapy. Użytkownik może odczytać wszystkie oferty także z listy, w tym punkty bez współrzędnych. [Schemat Polski](OFFLINE_MAP.md) pozwala porównać miejscowości bez pobierania zewnętrznych kafelków w trybie demonstracyjnym.

## Kluczowe mechanizmy bezpieczeństwa i domeny

### 1. Wielodostępność (Multi-tenancy fail-closed)
- Każda encja należąca do wypożyczalni oraz powiązane tabele zależne (`Product`, `Customer`, `Rental`, `RentalItem`, `RentalReview`, `RentalItemReview`, `ReservationHold`, `CompanyInfo`, `BusinessHoursSchedule`, `BusinessHoursDay`, `BusinessHoursException`, `PriceRule`, `DiscountCode`, `Voucher`, `Invoice`, `InvoiceCounter`, `MarketplaceOrder`, `GuestOrderAccessToken`, `GoogleCalendarConfig`, `GoogleCalendarEvent`, `AuditLog` itd.) posiadają globalny filtr `HasQueryFilter` w `ApplicationDbContext` (`0` ostrzeżeń EF Core `10622`).
- Odczyt oraz masowa zmiana lub usunięcie danych bez ustawionego kontekstu tenanta (`RequireTenant(tenantId)`) lub bez jawnego przełączenia w tryb administracyjny/systemowy (`EnableSystemCrossTenantAccess()`) kończy się wyjątkiem `MissingTenantScopeException`, więc pominięty wybór zakresu nie ujawnia danych innych wypożyczalni. Pojedyncze zapytanie może objąć wszystkie wypożyczalnie tylko przez widoczne w kodzie `IgnoreQueryFilters()`.
- Publiczne żądania API identyfikują wypożyczalnię nagłówkiem `X-Tenant-Id` (weryfikowanym przez middleware), a połączenia SignalR (`/hubs/rentals`) weryfikują przynależność zalogowanego użytkownika do `tenant-id` przed dołączeniem do grupy.

### 2. Transakcje, blokady i spójność płatności Stripe

Katalog i panel używają tego samego algorytmu zajętości. W obrębie wypożyczalni decyduje maksymalna liczba sztuk zajętych jednocześnie w przedziale od odbioru do zwrotu. Zmiana grupy produktów i przejęcie blokad przez płatność są osobnymi operacjami transakcyjnymi. [ADR-0006](adr/0006-availability-and-checkout.md) opisuje ich kolejność, zakres i testy.
- Cykl życia wypożyczenia (wydanie sprzętu, zwrot, rozliczenie uszkodzeń, aktualizacja licznika `Product.HowManyRented`, zwroty płatności i kaucji, anulowanie) jest scentralizowany w `RentalLifecycleService`.
- Zewnętrzne wywołania HTTP do **Stripe** (`RefundAsync`, tworzenie sesji Checkout) są wykonywane **ściśle poza transakcjami bazy danych** i poza blokadami wierszy `SELECT ... FOR UPDATE`, z deterministycznymi kluczami idempotentności i automatycznym ponawianiem transakcji przy błędach serializacji PostgreSQL (`40001` / `40P01` w `PostgresSerializationRetry`).
- [Wystawienie faktury](adr/0004-immutable-vat-snapshots-and-ksef-fa3-xsd.md) blokuje wynajem przed odczytem kwot, zachowuje dane stron i pozycji oraz przydziela numer w ramach wypożyczalni i roku. Starsze faktury bez zapisu pozycji korzystają z danych wynajmu.

### 3. Ochrona prywatnych dokumentów PDF i sekretów OAuth
- Publiczne zasoby graficzne (`images/*` — warianty `w400`, `w800`, `w1280` generowane przez `Kadr`) są serwowane z nagłówkiem `Cache-Control: public, max-age=604800`.
- Prywatne umowy najmu i dokumenty PDF (`contracts/*`, `rentals/*`) trafiają w `AppDataFileStorage` do odizolowanego podkatalogu `_private` (niedostępnego przez statyczne `/files/*`) i są udostępniane wyłącznie przez krótkotrwałe linki podpisane kryptograficznie (`/api/private-files/{token}`, `ITimeLimitedDataProtector`, `Cache-Control: private, no-store`).
- Tokeny odświeżania `GoogleCalendarConfig.RefreshToken` są szyfrowane w spoczynku przez `IDataProtectionProvider` (prefiks `enc:v1:`), a parametr `state` przepływu OAuth2 jest chroniony podpisem kryptograficznym powiązanym z bieżącym użytkownikiem i tenantem.

### 4. Strefy czasowe i izolacja trybu Demo
- Wszystkie granice biznesowe najmu, raportów, dashboardu i faktur są wyliczane w strefie `Europe/Warsaw` przez `PolishTimeZone` / `PolishRentalTime` (zakaz wywoływania `.ToLocalTime()` na znacznikach serwerowych).
- Wypożyczalnie demonstracyjne (`Tenant.IsDemo = true`, tworzone m.in. przez `/Account/Demo`) mają twardą blokadę wysyłki prawdziwych wiadomości SMS i e-mail (`DemoAwareEmailSender`, `DemoAwareSmsSender` oraz pomijanie w `RentalReminderService` i `ReviewRequestService`), są wykluczane z `/sitemap.xml` i automatycznie sprzątane po upływie `DemoExpiresAtUtc` przez `DemoTenantCleanupService`.

### 5. Praca za reverse proxy (Azure App Service Linux)
- Potok HTTP konfiguruje `ForwardedHeadersMiddleware` (`X-Forwarded-For`, `X-Forwarded-Proto`) z zaufaniem do sieci prywatnych i adresacji link-local Azure App Service (`169.254.0.0/16`), dzięki czemu limiter zapytań (`api`, `auth`, `session`, `ai`) partycjonuje ruch po rzeczywistym adresie IP klienta i jest odporny na spoofing nagłówka z niezaufanych adresów publicznych.

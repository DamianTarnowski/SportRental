# Przewodnik deweloperski — SportRental (RentSpot)

Praktyczny opis konfiguracji środowiska lokalnego, uruchamiania zunifikowanej aplikacji, migracji bazy danych, testów integracyjnych i bramki jakości **Kombajn**.

---

## Wymagania wstępne

- **.NET 11 SDK** (`net11.0`, sprawdzisz przez `dotnet --info`).
- **PostgreSQL 16/17** (lokalnie lub na zdalnym hoście testowym).
- **Narzędzie EF Core CLI:** `dotnet tool install --global dotnet-ef`.
- **Azure CLI** (`az login`) — jeśli korzystasz ze zdalnego Azure Key Vault w środowisku deweloperskim; alternatywnie lokalnie możesz użyć `dotnet user-secrets` lub zmiennych środowiskowych.
- **Node.js 20+** — wyłącznie przy przebudowie arkusza TailwindCSS lub lokalnym uruchamianiu pakietu Playwright (`tests/e2e`).

---

## Sekrety i konfiguracja (Zero sekretów w repozytorium)

Repozytorium jest **publiczne** — w kodzie, testach ani plikach `appsettings*.json` nigdy nie umieszczamy haseł, kluczy API ani connection stringów.

### 1. Przez `dotnet user-secrets` (zalecane lokalnie bez chmury)
```bash
cd SportRental.Admin
dotnet user-secrets set "KeyVault:Url" ""
dotnet user-secrets set "ConnectionStrings:DefaultConnection" "Host=localhost;Port=5432;Database=sportrental_dev;Username=postgres;Password=<TWOJE_HASLO>"
dotnet user-secrets set "Jwt:SigningKey" "<LOSOWY_KLUCZ_MIN_32_ZNAKI>"
dotnet user-secrets set "Admin:DevEmail" "admin@local.test"
dotnet user-secrets set "Admin:DevPassword" "<SILNE_HASLO_DEV>"
```

### 2. Przez Azure Key Vault
Ustaw `KeyVault:Url` na adres swojego sejfu (`https://<TWOJ_KEYVAULT>.vault.azure.net/`) i zaloguj się przez `az login`. Dostawca konfiguracji automatycznie mapuje podwójny myślnik `--` na dwukropek `:` (np. `ConnectionStrings--DefaultConnection`, `Stripe--SecretKey`, `Email--Smtp--Password`, `Storage--AzureBlob--ConnectionString`). Szczegóły w [AZURE_KEY_VAULT_SETUP.md](setup/AZURE_KEY_VAULT_SETUP.md).

---

## Kompilacja i uruchomienie (jeden proces)

Od czasu migracji na zunifikowany **Blazor Web App** (`InteractiveAuto` + `InteractiveServer` + `Static SSR`) cała platforma — landing, marketplace klienta, panel partnera, SignalR oraz REST API `/api/*` — uruchamia się **w jednym procesie `SportRental.Admin`**:

```bash
# 1. Przywrócenie pakietów (wraz z weryfikacją SHA-256 lokalnego feedu Ziarno w nuget/pakiety.props)
dotnet restore SportRentalHybrid.sln

# 2. Kompilacja całego rozwiązania (oczekiwane: 0 błędów, 0 ostrzeżeń)
dotnet build SportRentalHybrid.sln -c Release

# 3. Uruchomienie zunifikowanej aplikacji (Marketplace + Panel Admin + API + Swagger w Dev)
dotnet run --project SportRental.Admin --urls "http://localhost:5001"
```

Najważniejsze ścieżki po uruchomieniu pod `http://localhost:5001`:
- `/` oraz `/home` — strona główna marketplace'u (Static SSR + wyszukiwarka).
- `/products`, `/map`, `/cart`, `/checkout`, `/my-rentals` — widoki klienckie (`InteractiveAuto`).
- `/Account/Demo` — natychmiastowe utworzenie syntetycznej wypożyczalni demonstracyjnej i logowanie bez hasła.
- `/Account/Login`, `/Account/Register` — logowanie i rejestracja partnera wypożyczalni.
- `/dashboard`, `/admin/*` — panel administracyjny wypożyczalni (`InteractiveServer`).
- `/swagger` — dokumentacja OpenAPI (dostępna w środowisku `Development`).
- `/health` — endpoint diagnostyczny zdrowia instancji i bazy danych.

---

## Migracje EF Core (`SportRental.Infrastructure`)

Kontekst `ApplicationDbContext` oraz wszystkie migracje znajdują się w projekcie `SportRental.Infrastructure`, natomiast projektem startowym jest `SportRental.Admin`:

```bash
# Zastosowanie migracji na bazie danych
dotnet ef database update \
  --project SportRental.Infrastructure \
  --startup-project SportRental.Admin

# Dodanie nowej migracji
dotnet ef migrations add <NazwaMigracji> \
  --project SportRental.Infrastructure \
  --startup-project SportRental.Admin

# Wyświetlenie listy migracji
dotnet ef migrations list \
  --project SportRental.Infrastructure \
  --startup-project SportRental.Admin
```

> [!TIP]
> Jeśli w współdzielonej bazie PostgreSQL użytkownik aplikacyjny nie jest właścicielem starszych tabel i `ALTER TABLE` zwraca błąd uprawnień, wykonaj jednorazowo jako administrator bazy: `REASSIGN OWNED BY <stary_wlasciciel> TO <uzytkownik_apki>;`.

---

## Zasoby statyczne i CSS

- Biblioteki zewnętrzne (`leaflet@1.9.4`, `croppie@2.6.5`), ekosystem **MudBlazor 9.14** (`MudBlazor.FontIcons.MaterialSymbols`, `CodeBeam.MudBlazor.Extensions`, `Heron.MudCalendar`, `MudBlazor.Translations`) oraz fonty (`Outfit`, `Inter`, `IBM Plex Mono`) są serwowane lokalnie — aplikacja nie wykonuje żadnych połączeń do zewnętrznych serwerów CDN ani Google Fonts.
- Pakiety **Ziarno `0.1.0-eduedu.55`** (12-pakietowe domknięcie w `ziarno-packages/`) są weryfikowane skrótami SHA-256 w `nuget/pakiety.props` przed każdym `restore`/`build`; przy podbijaniu wydania używaj `tools/dostarcz-paczki.ps1`.
- Po zmianie klas narzędziowych TailwindCSS w `SportRental.Client`:
  ```bash
  cd SportRental.Client
  npm install
  npm run build:css
  ```
- Pamiętaj o zachowaniu spójności współdzielonych arkuszy Design Systemu (`wwwroot/css/ds/styles.css`, `wwwroot/css/ds/overrides.css`).

---

## Konwencje inżynierskie (obowiązkowe)

1. **Multi-tenancy fail-closed:** W serwisach i komponentach korzystających z `IDbContextFactory<ApplicationDbContext>` zawsze wywołuj `db.RequireTenant(tenantId)` (lub korzystaj z metod pomocniczych fabryki tenanta). `db.EnableSystemCrossTenantAccess()` jest dozwolone wyłącznie dla operacji globalnych (`SuperAdmin`, agregaty marketplace, workery systemowe).
2. **Strefa czasowa Polski:** Do obliczania „dzisiaj”, północy, początku miesiąca i granic wynajmu zawsze używaj `PolishTimeZone` / `PolishRentalTime` (`Europe/Warsaw`). Nigdy nie wywołuj `.ToLocalTime()` na serwerze.
3. **Brak kodów QR w UI i spójny font PDF:** W interfejsie użytkownika i wydrukach etykiet (`QrLabelGenerator`) używamy wyłącznie kodów kreskowych **Code 128** (`BarcodeGenerator`). Wszystkie dokumenty QuestPDF (umowy, faktury VAT z zamrożonym snapshotem nabywcy oraz arkusze etykiet) rejestrują osadzony font `Outfit` przez `QuestPdfFontRegistrar.EnsureRegistered()`.
4. **Ochrona trybu Demo:** Nigdy nie omijaj `DemoAwareEmailSender` ani `DemoAwareSmsSender` — wypożyczalnie z `Tenant.IsDemo == true` nie mogą wysyłać prawdziwych e-maili ani SMS-ów.
5. **Modele AI (`Ziarno`) i kontekst ekranu:** Domyślny model czatu i asystenta to `gpt-6.1-sol-eu` (głosowy: `gpt-6-luna-eu`), bez niestandardowego parametru `temperature`. Każdy routowany widok panelu partnera (`/dashboard`, `/admin/*`) musi deklarować `<ZiarnoPageContext>`.
6. **MudBlazor 9 i WCAG 2.1 AA:** Dialogi przyjmują `[CascadingParameter] IMudDialogInstance`, kontrolki `<MudProgressCircular>` / `<MudProgressLinear>` mają jawny `aria-label`, a dla poziomego pozycjonowania `flex` opakowujemy `<MudTextField>` / `<MudAutocomplete>` w zewnętrzny `<div>` (nie ustawiamy `Style="flex: ..."` bezpośrednio na kontrolce wejściowej).
7. **Zero ostrzeżeń kompilatora:** Przed commitem upewnij się, że `dotnet build SportRentalHybrid.sln -c Release --no-incremental` kończy się wynikiem `0 Warning(s), 0 Error(s)`.

---

## Testy i bramka Kombajn

Szczegółowy opis uruchamiania testów xUnit, bUnit, Playwright E2E i bramki `kombajn gate` znajduje się w [TESTING_GUIDE.md](TESTING_GUIDE.md). Skrót najważniejszych poleceń:

```bash
# Testy komponentów i kontraktów klienta (bUnit + xUnit)
dotnet test SportRental.Client.Tests -c Release

# Testy integracyjne hosta, API i PostgreSQL (z pominięciem zewnętrznych usług chmurowych)
dotnet test SportRental.Admin.Tests -c Release --filter "Category!=RequiresLiveServices&Category!=RequiresLiveDb"

# Weryfikacja synchronizacji plików zarządzanych przez Kombajn
kombajn sync --app . --check
```

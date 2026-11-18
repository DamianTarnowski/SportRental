# SportRental.DbTool — Read-Only PostgreSQL Inspector

Samodzielne narzędzie konsolowe CLI (`Spectre.Console` + `Npgsql 10.0.2`, `.NET 11`) do szybkiej, **wyłącznie odczytowej (`SELECT`)** diagnostyki lokalnej lub deweloperskiej bazy PostgreSQL poza głównym plikiem rozwiązania `SportRentalHybrid.sln`.

---

## Uruchomienie

1. Skopiuj `appsettings.json` do lokalnego pliku `appsettings.Development.json` (ignorowanego przez Git) lub przekaż connection string zmienną środowiskową:
   ```powershell
   $env:ConnectionStrings__sr_dev = "Host=localhost;Port=5432;Database=sportrental_dev;Username=postgres;Password=..."
   ```
2. Uruchom narzędzie:
   ```powershell
   dotnet run --project SportRental.DbTool
   ```

---

## Funkcje

1. **Wybór profilu połączenia** z konfiguracji (`appsettings.Development.json` / zmienne środowiskowe).
2. **Lista tabel** wraz z liczbą kolumn i metadanymi schematu `information_schema`.
3. **Wykonywanie zapytań `SELECT`** (wymuszony tryb read-only, limit `100` wierszy na ekranie, formatowanie tabelaryczne `Spectre.Console`).
4. **Szybkie statystyki domenowe** (`Tenants`, `Products`, `Customers`, `Rentals`, aktywne `ReservationHolds`).
5. **Historia ostatnich 20 zapytań** w bieżącej sesji oraz **eksport wyników do CSV**.

---

## Bezpieczeństwo

- Narzędzie **nie zawiera żadnych zahardkodowanych haseł ani adresów serwerów** — wszystkie parametry połączenia pochodzą wyłącznie z lokalnego, nieśledzonego `appsettings.Development.json` lub zmiennych środowiskowych.
- Zapytania modyfikujące dane (`INSERT`, `UPDATE`, `DELETE`, `DROP`, `ALTER`, `TRUNCATE`) są odrzucane przed wysłaniem do PostgreSQL.

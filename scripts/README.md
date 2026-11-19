# Skrypty jakości i budowania (`scripts/qa`)

Katalog zawiera artefakty wykorzystywane przez deterministyczną bramkę jakości (`kombajn.toml`) oraz lokalną weryfikację spójności zestawów testowych:

| Plik | Przeznaczenie |
|---|---|
| `qa/baza.toml` | Szablon bazy PostgreSQL i syntetycznego seeda startowego dla izolowanych klonów testowych. |
| `qa/build-tests.sh` | Deterministyczne budowanie zestawów `SportRental.Client.Tests` i `SportRental.Admin.Tests` z zachowaniem drzew źródeł dla testów kontraktowych UI. |
| `qa/client-required.txt` | Katalog wymaganych przypadków testowych projektu `SportRental.Client.Tests` (`140` testów). |
| `qa/admin-required.txt` | Katalog wymaganych przypadków testowych projektu `SportRental.Admin.Tests` (`791` testów). |
| `qa/e2e-required.txt` | Katalog wymaganych scenariuszy Playwright E2E i dostępności WCAG 2.1 AA (`100` testów). |
| `deploy/publish-azure-linux.ps1` | Bezpieczna publikacja `linux-x64` pod Azure App Service Linux z kontrolą czystego drzewa Git i gałęzi `main`. |
| `deploy/verify-production.ps1` | Bezsekretna weryfikacja wdrożenia produkcyjnego (`/health`, `/health/ready`, `/api/legal/info`, HSTS/CSP, SEO, blokady 404, 301). |

## Podstawowe polecenia deweloperskie

```bash
# Kompilacja całego rozwiązania (.NET 11, 0 ostrzeżeń)
dotnet build SportRentalHybrid.sln -c Release -warnaserror

# Uruchomienie zunifikowanej aplikacji (SSR + InteractiveAuto + InteractiveServer + REST API)
dotnet run --project SportRental.Admin --urls http://localhost:5001

# Jednorazowe zasilenie bazy danymi demonstracyjnymi
dotnet run --project SportRental.Admin -- --seed-demo --seed-email=owner@example.test

# Uruchomienie testów xUnit / bUnit
dotnet test SportRental.Client.Tests -c Release
dotnet test SportRental.Admin.Tests -c Release
```

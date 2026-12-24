# Przewodnik programisty

[Instrukcja uruchomienia](../docs/QUICKSTART.md) prowadzi od pobrania kodu do pierwszego produktu widocznego dla klienta. Poniżej znajdziesz ścieżki do kodu, sposób pracy z migracjami i testy przydatne przy zmianach.

## Narzędzia

| Narzędzie | Zastosowanie |
| --- | --- |
| [SDK .NET](../global.json) | Kompilacja wszystkich sześciu projektów rozwiązania. Sprawdź wybór SDK przez `dotnet --version` w katalogu repozytorium. |
| PostgreSQL 16 lub 17 | Osobna baza deweloperska i odrębna baza robocza testów integracyjnych. |
| `dotnet-ef` 10.0.16 | Tworzenie i przegląd migracji. Dopasuj wydanie do [wersji EF Core](../Directory.Packages.props). |
| Node.js 24 | Przebudowa CSS i scenariusze przeglądarkowe. |

## Zmiana funkcji

| Gdy zmieniasz | Sprawdź w pierwszej kolejności |
| --- | --- |
| Katalog i dostępność | [Widok](../SportRental.Client/Pages/Products.razor), [obsługa filtrów](../SportRental.Client/Pages/Products.razor.cs), [termin](../SportRental.Shared/Time/RentalPeriod.cs), [API](../SportRental.Admin/Api/Endpoints.Catalog.cs) |
| Wywołania klienta | [ApiService](../SportRental.Shared/Services/ApiService.cs) i [ServerClientHttpHandler](../SportRental.Admin/Services/ClientHosting/ServerClientHttpHandler.cs). Testuj obie ścieżki InteractiveAuto. |
| Koszyk i płatność | [CartService](../SportRental.Shared/Services/CartService.cs), [zmiana blokad](../SportRental.Admin/Api/Endpoints.Rebooking.cs) i [przygotowanie płatności](../SportRental.Admin/Payments/CheckoutReservations.cs) |
| Operacje pracownika | [Ekran wynajmów](../SportRental.Admin/Components/Pages/Admin/Rentals.razor), [reguły wydania i rozliczeń](../SportRental.Admin/Services/Guards/RentalGuards.cs) |
| Dane i izolacja firm | [ApplicationDbContext](../SportRental.Infrastructure/ApplicationDbContext.cs), [migracje](../SportRental.Infrastructure/Migrations), [reguły dostępu](adr/0002-multi-tenancy-query-filters-and-require-tenant.md) |

## Konfiguracja

Ustawienia poufne pochodzą ze zmiennych środowiska lub lokalnego magazynu .NET User Secrets dla projektu `SportRental.Admin`. Konfigurację wdrożenia opisuje [przewodnik Azure Key Vault](setup/AZURE_KEY_VAULT_SETUP.md). Do publicznego repozytorium nie zapisuj haseł, kluczy, tokenów ani pełnych parametrów połączeń.

W trybie deweloperskim host udostępnia [Swagger](http://localhost:5001/swagger), [stan usługi](http://localhost:5001/health) i [gotowość](http://localhost:5001/health/ready). Domyślne ścieżki to `/` dla partnerów, `/home` dla klientów, `/dashboard` dla zalogowanego personelu oraz `/api` dla operacji HTTP.

## Migracje EF Core

Zwykły start hosta na bazie deweloperskiej stosuje istniejące migracje. Przy zmianie modelu uruchom z katalogu repozytorium poniższe polecenia. Fabryka projektowa korzysta ze zmiennej środowiska `ConnectionStrings__DefaultConnection`.

```bash
dotnet ef migrations list --no-connect --project SportRental.Infrastructure --startup-project SportRental.Admin
dotnet ef migrations has-pending-model-changes --project SportRental.Infrastructure --startup-project SportRental.Admin
```

Dla nowej zmiany wygeneruj migrację z opisową nazwą, np. `dotnet ef migrations add NazwaZmiany --project SportRental.Infrastructure --startup-project SportRental.Admin`. Przejrzyj operacje `Up` i `Down`, a także zmiany migawki modelu. Po kompilacji powtórz kontrolę zgodności modelu i uruchom [bramkę aktualizacji](TESTING_GUIDE.md#pełna-bramka).

## Pakiety i style

- Wersje NuGet znajdują się w [Directory.Packages.props](../Directory.Packages.props). Odtwarzanie w trybie `--locked-mode` powinno działać bez modyfikacji plików blokad.
- [Reguły MSBuild](../nuget/pakiety.props) sprawdzają skróty SHA-256 paczek Ziarno. Pliki w [lokalnym źródle](../ziarno-packages/README.md) są gotowe do użycia po sklonowaniu.
- Po zmianie klas narzędziowych Tailwind uruchom `npm ci`, a następnie `npm run build:css` w katalogu `SportRental.Client`. Zachowaj wynik w `wwwroot/css/tailwind.css`.
- Widok klienta trzeba sprawdzić w jasnym i ciemnym motywie, klawiaturą i przy szerokości 320 px. Testy Playwright używają ustawień z [manifestu](../kombajn.toml).

## Reguły domenowe

1. W panelu partnera ustaw zakres przez `RequireTenant` lub `CreateTenantDbContextAsync`. Odczyt wielu firm wymaga jawnego zakresu i kontroli widoczności rekordów.
2. Do terminów wypożyczeń stosuj `PolishRentalTime` i `RentalPeriod`. Rezerwacje zapisujemy w UTC. Różnice przy zmianie czasu opisuje [ADR-0006](adr/0006-availability-and-checkout.md).
3. Zweryfikuj stan ponownie w transakcji zapisu. Nie wywołuj dostawców zewnętrznych w transakcji `Serializable`.
4. Na etykietach i w interfejsie używaj kodów kreskowych Code 128. Wypożyczalnie demonstracyjne nie wysyłają rzeczywistych SMS-ów ani wiadomości e-mail.
5. Ustawienia automatyzacji asystenta należą do wypożyczalni. Zachowaj rejestrowanie zmian i kontekst ekranu.
6. Zmiany w testach wprowadzaj razem z ich katalogiem wymaganych przypadków. [Przewodnik testowania](TESTING_GUIDE.md) opisuje testy lokalne, odbiór i wymagane dowody.

# Budowanie i weryfikacja RentSpot

## Pierwsze uruchomienie

Z katalogu głównego repozytorium wykonaj poniższe polecenia. Wersję SDK określa [global.json](../global.json).

```bash
dotnet restore SportRentalHybrid.sln --locked-mode
dotnet build SportRentalHybrid.sln -c Release --no-restore -warnaserror
dotnet test SportRental.Client.Tests -c Release --no-build
```

[Instrukcja uruchomienia](../docs/QUICKSTART.md) pokazuje, jak ustawić osobną bazę i otworzyć demonstrację przez `/Account/Demo`. Przed uruchomieniem testów serwera przygotuj [środowisko testowe PostgreSQL](../doc/TESTING_GUIDE.md). Zestaw integracyjny czyści tabele w swojej bazie roboczej.

## Bramka jakości

[Manifest](../kombajn.toml) określa polecenia publikacji, kompilację projektów testowych, migracje, zależności i warunki zaliczenia. [Przewodnik testowania](../doc/TESTING_GUIDE.md) opisuje osobno czystą instalację, aktualizację ze starszej wersji i dodatkowe testy przeglądarek.

| Plik | Rola w przebiegu |
| --- | --- |
| [qa/baza.toml](qa/baza.toml) | Określa, jak przygotować schemat PostgreSQL do klonowania. Poszczególne testy tworzą własne dane przykładowe. |
| [qa/build-tests.sh](qa/build-tests.sh) | Kompiluje oba projekty testowe. Dołącza źródła z bieżącego commita potrzebne testom sprawdzającym kod i dokumentację. |
| [qa/client-required.txt](qa/client-required.txt) | Przypadki klienta Blazor i kontraktów HTTP. |
| [qa/admin-required.txt](qa/admin-required.txt) | Przypadki serwera, API i bazy. |
| [qa/e2e-required.txt](qa/e2e-required.txt) | Scenariusze Playwright i skany dostępności. |

Po dodaniu testu lub zmianie jego nazwy zaktualizuj właściwy katalog w tym samym commicie. Liczbę przypadków możesz odczytać z bieżącej wersji plików.

```bash
awk 'NF && !/^[[:space:]]*#/ { n[FILENAME]++; total++ } END { for (file in n) print file, n[file]; print "Razem", total }' scripts/qa/*-required.txt
```

## Przygotowanie wydania

- [deploy/publish-azure-linux.ps1](deploy/publish-azure-linux.ps1) przygotowuje paczkę `linux-x64` i sprawdza stan Git. Domyślną gałęzią publikacji jest `main`.
- [deploy/verify-production.ps1](deploy/verify-production.ps1) sprawdza działanie wskazanego wdrożenia. Procedurę operacyjną zawiera [lista kontrolna wydania](../doc/PRODUCTION_GO_LIVE_CHECKLIST.md).

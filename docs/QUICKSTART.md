# RentSpot lokalnie

Uruchamiasz jeden projekt, `SportRental.Admin`. Ten sam proces udostępnia panel partnera, katalog klienta, API i SignalR. Do obejrzenia aplikacji, utworzenia przykładowego wynajmu i sprawdzenia koszyka wystarczą .NET i PostgreSQL.

## Wymagania

- Użyj SDK .NET 11 z [global.json](../global.json). Pliki blokady powstały z SDK 11.0.101.
- Przygotuj osobną pustą bazę PostgreSQL 16 lub 17. Konto aplikacji musi mieć prawo do utworzenia schematów i tabel w tej bazie.
- Pakiety Ziarno i Kombajn są w repozytorium. Pozostałe zależności pobierze NuGet. Gotowe style są w repozytorium, więc do startu aplikacji nie potrzeba Node.js.

## Pobieranie i kompilacja

Domyślnie Git pobiera do pracy gałąź główną. Jeśli na GitHubie oglądasz inną gałąź, po wejściu do katalogu wybierz ją poleceniem `git switch nazwa-gałęzi` przed przywróceniem pakietów. Wersja SDK, schemat bazy i lista testów zależą od wybranej wersji kodu.

```bash
git clone https://github.com/DamianTarnowski/SportRental.git
cd SportRental
dotnet --version
dotnet restore SportRentalHybrid.sln --locked-mode
dotnet build SportRentalHybrid.sln -c Release --no-restore -warnaserror
```

## Połączenie z bazą

Aplikacja przy starcie wykonuje migracje. Wybierz wyłącznie bazę przeznaczoną do lokalnej oceny. W poniższych przykładach terminal poprosi o pełną wartość połączenia i ukryje wpisywany tekst. Ustawienia działają w bieżącej sesji.

### PowerShell 7

```powershell
$env:ConnectionStrings__DefaultConnection = Read-Host "Połączenie z bazą deweloperską" -MaskInput
$env:Storage__Provider = "AppData"
$env:Email__Smtp__Enabled = "false"
$env:Sms__Provider = "Console"
$env:BackgroundServices__Enabled = "false"
dotnet run --project SportRental.Admin -c Release --no-build --launch-profile http
```

### Bash

```bash
read -r -s -p 'Połączenie z bazą deweloperską: ' ConnectionStrings__DefaultConnection
printf '\n'
export ConnectionStrings__DefaultConnection
export Storage__Provider=AppData
export Email__Smtp__Enabled=false
export Sms__Provider=Console
export BackgroundServices__Enabled=false
dotnet run --project SportRental.Admin -c Release --no-build --launch-profile http
```

Profil `http` uruchamia środowisko `Development` na porcie 5001. Pliki trafiają do magazynu lokalnego, a powiadomienia zewnętrzne i zadania cykliczne są wyłączone. Aby po próbie usunąć zmienne z sesji, zamknij terminal. Ustawienia można też przechowywać w .NET User Secrets dla projektu `SportRental.Admin`.

## Panel przykładowej wypożyczalni

1. Sprawdź [stan hosta](http://localhost:5001/health).
2. Otwórz [demo](http://localhost:5001/Account/Demo). Aplikacja założy odrębną wypożyczalnię z przykładowymi danymi.
3. Na pulpicie sprawdź wydania i zwroty, potem przejdź do **Wynajmów**. Zmień datę i porównaj liczbę wolnych sztuk.
4. W osobnym oknie otwórz [katalog klienta](http://localhost:5001/products). Produkty demonstracyjne są ukryte. Pusty katalog po pierwszym uruchomieniu jest prawidłowy.

## Pierwsza oferta

1. W osobnym profilu przeglądarki otwórz [rejestrację wypożyczalni](http://localhost:5001/Account/RegisterOwner). Użyj fikcyjnych danych i domeny `.test`.
2. W **Ustawieniach firmy** wpisz adres, miasto i województwo. W **Produktach** wybierz **Nowy produkt**. Ustaw nazwę, SKU, cenę dzienną, liczbę sztuk i widoczność. Jako adres obrazu możesz podać `/images/outdoors/skis.webp`.
3. Otwórz [wyszukiwarkę](http://localhost:5001/home) w oknie prywatnym. Znajdź swój produkt i wybierz **Jutro**. Sprawdź cenę oraz liczbę wolnych sztuk. Dodaj produkt do koszyka.
4. W drugiej, niezależnej sesji wyszukaj ten sam produkt na ten sam termin. Liczba wolnych sztuk powinna spaść o jeden. Wybierz inny, rozłączny termin, aby porównać wyniki.

Zatrzymaj się na podsumowaniu. Płatności, rzeczywiste powiadomienia, zewnętrzne usługi AI i przesyłanie dokumentów do KSeF wymagają osobnej konfiguracji. Do prób płatności służy [przewodnik po środowisku testowym Stripe](../doc/setup/STRIPE_SANDBOX_GUIDE.md).

## Gdy coś nie działa

| Objaw | Gdzie sprawdzić |
| --- | --- |
| `NU1004` podczas odtwarzania pakietów | Porównaj `dotnet --version` i `dotnet workload list` z wersją SDK. Starsze manifesty WebAssembly w profilu użytkownika mogą zmienić wymagane wersje. Spróbuj w czystym profilu `DOTNET_CLI_HOME`. |
| Brak połączenia przy starcie | Sprawdź, czy zmienna połączenia jest ustawiona w tym samym terminalu, w którym uruchamiasz host. |
| Błąd tworzenia tabel lub schematu | Sprawdź właściciela pustej bazy i uprawnienia konta. |
| Oferta niewidoczna | Sprawdź, czy wypożyczalnia nie jest demonstracyjna, a produkt jest aktywny, widoczny i ma ustawiony stan magazynowy. Wyczyść filtry katalogu. |
| Błąd przy zmianie dat | Godziny odnoszą się do Polski. Odbiór i zwrot muszą przypadać w godzinach pracy punktu. |

[API w trybie Development](http://localhost:5001/swagger) · [Przewodnik testowania](../doc/TESTING_GUIDE.md) · [Dokumentacja programisty](../doc/DEVELOPER_GUIDE.md)

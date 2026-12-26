# RentSpot lokalnie

Uruchamiasz jeden projekt, `SportRental.Admin`. Ten sam proces udostępnia panel partnera, katalog klienta, API i SignalR. Do obejrzenia aplikacji, utworzenia przykładowego wynajmu i sprawdzenia koszyka wystarczą .NET i PostgreSQL.

Do obejrzenia dwóch obliczeń wystarczy przeglądarka. [Przesuń zwrot nart](https://app.aidamian.uk/portfolio/#pl/skis) lub [zmień czas wynajmu roweru](https://app.aidamian.uk/portfolio/#pl/bikes). Poniższe kroki uruchamiają pełną aplikację.

## Wymagania

- Użyj SDK .NET 11 z [global.json](../global.json). Pliki blokady powstały z SDK 11.0.101.
- Przygotuj osobną pustą bazę PostgreSQL 16 lub 17. Konto aplikacji musi mieć prawo do utworzenia schematów i tabel w tej bazie.
- Pakiety Ziarno i Kombajn są w repozytorium. Pozostałe zależności pobierze NuGet. Gotowe style są w repozytorium, więc do startu aplikacji nie potrzeba Node.js.

## Pobieranie i kompilacja

Profil `katalog` jest dostępny na `main`. Jeśli masz aktualną kopię, zacznij w katalogu głównym od sprawdzenia wersji SDK.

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
dotnet run --project SportRental.Admin -c Release --no-build --launch-profile katalog
```

### Bash

```bash
read -r -s -p 'Połączenie z bazą deweloperską: ' ConnectionStrings__DefaultConnection
printf '\n'
export ConnectionStrings__DefaultConnection
dotnet run --project SportRental.Admin -c Release --no-build --launch-profile katalog
```

Profil [`katalog`](../SportRental.Admin/Properties/launchSettings.json) włącza środowisko `Development` na porcie 5001, magazyn lokalny i wysyłkę SMS na konsolę. Wyłącza SMTP i zadania cykliczne. Zamknij terminal po próbie, aby zakończyć sesję ze zmienną połączenia.

## Pierwsza wycena

<img src="screenshots/29-mobile-sample.png" alt="Wycena nart na trzy godziny, kaucja 34,50 zł i cena 115 zł przy odbiorze" width="246" align="right" />

1. Otwórz [katalog](http://localhost:5001/products). Powinno być widać osiem ofert w Zakopanem i Gdyni. Wybierz **Jutro**, a następnie **Narty zjazdowe Sport 165**.
2. Wybierz taryfę godzinową i trzy godziny. Koszt to 120 zł. Przejdź na zaproponowaną taryfę dzienną za 115 zł. Godziny odbioru i zwrotu pozostają takie same.
3. Dodaj narty do koszyka. W drugiej karcie tej samej przeglądarki otwórz [koszyk](http://localhost:5001/cart). W obu kartach zobaczysz tę samą rezerwację.
4. W osobnym profilu przeglądarki otwórz ofertę na te same godziny. Ktoś już zajął ostatnią parę. Wybierz [Sprawdź ten termin](SHOWCASE.md#następny-wolny-termin) i zobacz cenę w kolejnym wolnym dniu.
5. W pierwszej karcie przejdź do podsumowania. Zobaczysz 115 zł przy odbiorze i 34,50 zł zwrotnej kaucji. Wróć do koszyka i usuń narty, aby od razu zwolnić blokadę.

[Przykładowe punkty](../SportRental.Admin/Data/SampleCatalog.cs) powstają wyłącznie w trybie deweloperskim, po jawnym włączeniu profilu i na bazie bez własnych produktów ani wynajmów. Wcześniejsza wizyta w panelu demo nie przeszkadza w ich utworzeniu. Ponowny start nie powiela danych. Profil `katalog` pomija lokalny plik `test-data.json`.

Oferty pozostają w tej bazie po restarcie. Dla sprzętu przykładowego serwer obsługuje wycenę i czasowe blokady, a rozpoczęcie płatności odrzuca. Jeśli dodasz sprzęt z własnego punktu, przed płatnością usuń z koszyka pozycje przykładowe.

<br clear="right" />

## Dwa rowery, jeden weekend

1. Otwórz [mapę z filtrem rowerów](http://localhost:5001/map?category=Rower) w profilu `katalog`.
2. Rozwiń **Wybierz termin** i naciśnij **Weekend**. W czystym katalogu cena za jedną sztukę od soboty o 9 do niedzieli o 17 wynosi **150 zł w Gdyni** i **290 zł w Zakopanem**.
3. Naciśnij **Pokaż na mapie** na karcie wypożyczalni, a potem **Zobacz ofertę**. Sprawdź kategorię, termin i cenę na liście. Cofnij się w przeglądarce, aby wrócić do porównania.
4. Wskaż punkt na mapie i wybierz odległość. Użyj **Wyczyść**, aby usunąć zapisaną pozycję. [Opis widoku lokalnego](../doc/OFFLINE_MAP.md) wyjaśnia, skąd pochodzi tło i jak działa filtr odległości.

## Panel przykładowej wypożyczalni

1. Sprawdź [stan hosta](http://localhost:5001/health).
2. Otwórz [demo](http://localhost:5001/Account/Demo). Aplikacja założy odrębną wypożyczalnię z przykładowymi danymi.
3. Na pulpicie sprawdź wydania i zwroty, potem przejdź do **Wynajmów**. Zmień datę i porównaj liczbę wolnych sztuk.
4. W osobnym oknie otwórz [katalog klienta](http://localhost:5001/products). Produkty prywatnego panelu demonstracyjnego są ukryte.

## Pierwsza oferta

Do pracy z własnymi danymi uruchom host z profilem `http` na bazie deweloperskiej. W czystej kopii i na pustej bazie profil `http` nie tworzy przykładowych ofert. W swoim środowisku sprawdź ustawienia magazynu, wysyłki i zadań w tle.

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

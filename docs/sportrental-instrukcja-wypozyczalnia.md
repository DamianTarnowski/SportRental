# RentSpot w wypożyczalni

[Galeria ekranów](SHOWCASE.md) · [Uruchomienie lokalne](QUICKSTART.md) · [Strona projektu](../README.md)

## Pierwsze otwarcie

Wejdź na stronę główną i wybierz **Wypróbuj panel na przykładowych danych** (`/Account/Demo`). Dostaniesz własny zestaw sprzętu, klientów i rezerwacji. W demonstracji możesz ćwiczyć wydanie, zwrot i opłacenie wynajmu. Sprzęt demonstracyjny jest ukryty w publicznym katalogu, a system nie wysyła prawdziwych SMS-ów ani e-maili do klientów demo.

Własną wypożyczalnię założysz pod `/Account/RegisterOwner`. Przygotuj nazwę punktu, adres e-mail właściciela i hasło o długości co najmniej 12 znaków.

![Pulpit właściciela z planem dnia i alertami](screenshots/05-partner-dashboard-light.png)

### Co sprawdzić na początku zmiany

- W **Planie na dziś** wybierz godzinę i nazwisko. Otworzysz wskazany wynajem. Ten sam klient może mieć kilka rezerwacji, więc sprawdź też numer i sprzęt.
- W części **Do sprawdzenia** przejdź do listy spóźnionych zwrotów, brakujących płatności albo umów.
- **Przychód dziś · plan** sumuje wartość wynajmów z odbiorem danego dnia. **Opłacono dziś** obejmuje pieniądze otrzymane dzisiaj. Wybierz kwotę, żeby sprawdzić, które rezerwacje ją tworzą.

## Przygotowanie oferty

| Ekran | Co zrobić |
| --- | --- |
| Dane firmy · `/admin/company-settings` | Uzupełnij nazwę, adres odbioru, dane kontaktowe i regulamin. Sprawdź współrzędne punktu na mapie. W ustawieniach płatności można podać identyfikator połączonego konta Stripe Connect. |
| Panel właściciela · `/admin/owner` | Sprawdź dane wypożyczalni, logo i kolory marki. |
| Godziny pracy · `/admin/business-hours` | Ustaw tygodniowe godziny obsługi. Dodaj wyjątki na święta i dni z inną godziną zamknięcia. Sprawdź osobno możliwość odbioru i zwrotu. |
| Produkty · `/admin/products` | Podaj nazwę, kod SKU, kategorię, liczbę sztuk i cenę za dzień. Dla sprzętu na godziny dodaj również stawkę godzinową. Wgraj zdjęcie. Możesz wydrukować etykiety Code 128 na arkuszu A4. |
| Cennik · `/admin/pricing` | Przypisz do sprzętu sezon i cenę. Sprawdź w katalogu klienta wycenę obejmującą dzień przed zmianą ceny i dzień po zmianie. |
| Kody i vouchery · `/admin/discount-codes`, `/admin/vouchers` | Ustal warunki rabatu lub przygotuj voucher. W zamówieniu z kilku punktów klient wpisuje kod przy właściwej wypożyczalni. |

## Wynajem przy ladzie

1. Wybierz **Nowy wynajem** na pulpicie albo wejdź w **Wynajmy** (`/admin/rentals`). Na telefonie użyj przycisku dodawania.
2. Wyszukaj klienta. Jeśli nie ma go na liście, dodaj go z poziomu formularza.
3. Wybierz termin i taryfę. W trybie **Godzinowy** sprawdź godzinę zwrotu i liczbę rozliczanych godzin.
4. Wybierz sprzęt po nazwie lub kodzie SKU. Możesz też zeskanować etykietę. Podaj liczbę sztuk i kliknij **Dodaj**.
5. Sprawdź sumę. Jeśli ustalasz z klientem inną cenę za cały wynajem, wpisz ją w polu **Cena indywidualna**.
6. Kliknij **Utwórz wynajem**. Jeśli podczas edycji inna osoba zmieniła rezerwację, odśwież dane i porównaj je z ustaleniami klienta.

Przykład z ekranu poniżej obejmuje dwa rowery na trzy godziny. Stawka 17 zł za sztukę i godzinę daje 102 zł. Po wpisaniu ceny indywidualnej do rozliczenia pozostaje 95 zł.

<img src="screenshots/15-mobile-hourly-rental.png" width="330" alt="Dwa rowery, trzy godziny i indywidualna cena 95 zł" />

## Przygotowanie sprzętu, wydanie i zwrot

Na liście **Wynajmy** wyszukaj nazwisko, numer wynajmu, umowę lub kod sprzętu. Rozwiń **Szczegóły**, żeby zobaczyć etapy obsługi oraz narzędzia do umów, faktur i wiadomości. Na wąskim ekranie wybierz przycisk ze strzałką. Z klawiatury użyj klawisza Enter lub spacji.

![Lista wynajmów z terminami, kwotami i akcją odpowiednią do etapu obsługi](screenshots/16-partner-rentals.png)

1. Przed wydaniem sprawdź umowę i płatność za wynajem. Jeśli umowy brakuje, w szczegółach wybierz **Wygeneruj umowę**. Po przyjęciu należności użyj **Oznacz jako opłacone**, wybierz metodę i zatwierdź płatność.
2. Wybierz **Wydaj sprzęt** albo odnajdź wynajem w zakładce **Do wydania** na stronie `/admin/equipment-handling`. Możesz rozpocząć od skanera `/admin/barcode-scanner`. Sprawdź stan sprzętu, zaznacz potwierdzenie i wybierz **Wydaj**.
3. Gdy klient oddaje sprzęt, otwórz **Do zwrotu**. Sprawdź pozycje i stan sprzętu. W formularzu **Przyjmij zwrot** wpisz ewentualną szkodę i sprawdź kwotę zwracanej kaucji przed potwierdzeniem.
4. W **Historii** odszukaj wynajem po jego numerze i sprawdź zapisane godziny. Widok obejmuje bieżący dzień i poprzednie 29 dni według ostatniego wydania lub zwrotu. Trafi tu również dzisiejszy zwrot z umowy podpisanej kilka miesięcy temu.

![Historia czynności z rozwiniętą listą sprzętu i numerem wynajmu](screenshots/17-equipment-history.png)

### Gdy nie można wydać sprzętu

| Sytuacja | Następny krok |
| --- | --- |
| Brakuje umowy lub płatności | Otwórz szczegóły tego wynajmu i uzupełnij brakujący etap. |
| Inna osoba nadal ma sprzęt | Sprawdź spóźnione zwroty i uzgodnij z klientem inny termin lub egzemplarz. |
| Klient przyszedł wcześniej | Sprawdź dostępność od chwili faktycznego wydania. Wcześniejszy odbiór może kolidować z trwającą rezerwacją. |
| Klient wpłacił tylko depozyt online | W zamówieniu internetowym kaucja zwrotna jest oddzielna od ceny najmu. Sprawdź saldo i wykorzystane vouchery. |

## Kalendarz

Na stronie `/admin/schedule` wybierz dzień, tydzień, miesiąc albo planer. W widoku miesiąca kliknij datę, aby otworzyć plan tego dnia. Na telefonie wybierz **Plan dnia** przy dacie. Planer ma własne sterowanie zakresem. Godziny dotyczą czasu w Polsce.

W zakładce **Wynajmy** zobaczysz wszystkie rezerwacje przypadające na ten dzień, również te, które zaczęły się wcześniej. **Wydania** i **Zwroty** pokazują właściwe godziny. **Umowy** zawierają dokumenty dla rezerwacji utworzonych tego dnia. W **Płatnościach** sprawdzisz kwoty pozostałe do zapłaty za wynajmy z odbiorem w tym dniu. Wybierz pozycję, aby otworzyć rozliczenie.

Aby wyświetlić rezerwacje w Google Calendar, Apple Calendar lub Outlooku, wybierz **Kopiuj adres** i dodaj subskrypcję iCal w swoim kalendarzu. Po użyciu **Odwołaj i wygeneruj nowy klucz** dodaj nowy adres na urządzeniach, które mają nadal odbierać aktualizacje.

![Kalendarz rezerwacji i ustawienia subskrypcji](screenshots/07-heron-calendar-ical-light.png)

## Płatności i dokumenty

W **Płatnościach** (`/admin/payments`) wyszukaj klienta, wynajem, fakturę lub numer KSeF. Numer wynajmu otwiera tę rezerwację. Sprawdź dane nabywcy przed wystawieniem faktury, w tym nazwę i NIP przy zakupie firmowym. Po wystawieniu możesz pobrać PDF lub XML FA(3). Przycisk **Eksport CSV faktur** służy do przygotowania rejestru dla księgowości. Obsługa wysyłki do KSeF wymaga konfiguracji wypożyczalni.

![Płatności i faktury w panelu](screenshots/08-invoices-ksef-fa3-light.png)

### Szkoda większa niż kaucja

Załóżmy, że klient uszkodził narty. Koszt naprawy to 95 zł, a pobrana kaucja wynosi 60 zł.

1. W formularzu **Przyjęcie zwrotu** wpisz 95 zł w polu **Za uszkodzenia**. Sprawdź podsumowanie. Jeśli całą kaucję przeznaczasz na naprawę, do zwrotu pozostaje 0 zł, a klient dopłaca 35 zł.
2. Po przyjęciu sprzętu otwórz **Płatności** i wybierz **Dopłaty za szkody**. Możesz również wejść w **Rozlicz szkodę** na karcie tego wynajmu.
3. Gdy otrzymasz 35 zł, wybierz **Rozlicz szkodę**, wskaż metodę i zatwierdź wpłatę. Zapis dotyczy wyłącznie szkody. RentSpot pozostawia kwotę usługi i wystawione dokumenty bez zmian.

Jeżeli wpłata została wpisana omyłkowo, wyszukaj numer wynajmu w **Płatnościach** i wybierz **Cofnij dopłatę**. Ta czynność koryguje zapis w panelu. Ewentualny zwrot pieniędzy klientowi wykonaj osobno.

### Zwrot oczekujący na potwierdzenie

W **Płatnościach** wybierz **Zwroty w toku**. Sprawdź numer, kwotę i rodzaj czynności. Po upływie 90 sekund możesz użyć **Dokończ zwrot**. Aplikacja odczyta wcześniejsze zlecenie i po potwierdzeniu rozliczy je na pierwotnych warunkach. Jeśli widzisz numer sprawy i prośbę o uzgodnienie płatności, przekaż je osobie obsługującej konto Stripe. [Instrukcja po przerwaniu połączenia](../doc/adr/0008-zwroty.md#co-zrobić-po-przerwie) opisuje kolejne kroki.

## Asystent

Na stronie `/admin/ai-settings` właściciel wybiera sposób zapisywania zmian. **Najpierw pokaż propozycję** pozwala pracownikowi zatwierdzić czynność. **Wykonuj od razu** daje asystentowi możliwość wykonania dozwolonej operacji automatycznie. Karta **Aktywny tryb zapisu** pokazuje, jakie ustawienie obowiązuje w wypożyczalni, również w trakcie edycji.

Limity wpisuj w USD. Możesz użyć przecinka lub kropki i podać do czterech miejsc po przecinku, np. `0,015`. Puste pole przywraca ustawienie platformy. Wartość `0` oznacza zerowy budżet. Oba limity obowiązują równocześnie.

Wybierz **Zapisz ustawienia**. Do czasu opuszczenia ekranu możesz użyć **Cofnij ostatni zapis**. Cofasz w ten sposób ustawienie, bez odwracania wcześniejszych działań asystenta. Jeśli w innym oknie zapisano nowsze wartości, skorzystaj z **Wczytaj aktualne ustawienia** i porównaj je przed kolejną zmianą.

![Ustawienia asystenta i limity kosztów](screenshots/09-ai-assistant-budgets-light.png)

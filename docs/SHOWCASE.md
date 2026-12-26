# RentSpot w praktyce

[Powrót do repozytorium](../README.md) · [Uruchom aplikację](QUICKSTART.md) · [Opis techniczny](../CASE_STUDY.md)

Poniższe ekrany pokazują przykładowe wypożyczalnie i dane testowe. Nowe zrzuty pochodzą z działającej aplikacji otwartej w Chromium i WebKit. Ilustracje strony głównej i dyscyplin przygotowano z pomocą narzędzia imagegen.

## Rezerwacja na telefonie

<details>
<summary>Obejrzyj drogę od wyszukania nart do podsumowania wyceny (23 sekundy)</summary>

<img src="screenshots/32-rezerwacja.webp" width="330" alt="Klient wpisuje Narty, wybiera jutro od 9 do 12, porównuje 120 i 115 zł, dodaje ostatnią parę i sprawdza kaucję 34,50 zł." />

Nagranie z profilu `katalog` pokazuje prawdziwy przebieg w przeglądarce przy szerokości 414 px. Kółko wskazuje dotknięcia ekranu. Skrócono oczekiwanie na odpowiedzi i lekko przyspieszono odtwarzanie. Podsumowanie przykładowe kończy próbę bez pobierania danych klienta i płatności.

</details>

[Otwórz nagranie w pełnym rozmiarze](screenshots/32-rezerwacja.webp) · [Powtórz kroki samodzielnie](QUICKSTART.md#pierwsza-wycena)

## Trzy pary nart

[Przesuń zwrot nart](https://app.aidamian.uk/portfolio/#pl/skis) i sprawdź, czy Joanna dostanie wolną parę. Przełącznik **EN** zmienia język bez utraty ustawień.

**Wersja offline z tabelą.** Otwórz [plik availability.html](availability.html) na GitHubie, wybierz **Download raw file** i uruchom pobraną kopię. Wykonaj poniższe kroki w zapisanym pliku.

1. Zostaw zwrot o **12:00**. Rano i po południu z nart korzystają inne osoby. Jedna para pozostaje wolna na cały wynajem Joanny.
2. Wybierz **Przykład ze zwrotem o 12:15**. Przez kwadrans na trzy pary przypadają cztery osoby. Włącz **Blokadę koszyka**, żeby zobaczyć również wcześniejszą przerwę w dostępności.
3. Naciśnij **Przesuń odbiór na 12:15**. Termin zwrotu Joanny pozostaje bez zmian. Rozwiń tabelę pod wykresem i sprawdź każdy odcinek dnia.

[![Trzy pary nart. Blokada koszyka i zwrot o 12:15 pozostawiają dwie przerwy w dostępności. Aplikacja proponuje odbiór o 12:15.](screenshots/34-ski-availability.png)](availability.html)

[Jak działa algorytm](../CASE_STUDY.md#co-zmieni-przesunięcie-zwrotu-o-kwadrans) · [Jak odtworzyć sprawdzenie danych](../doc/TESTING_GUIDE.md#przykład-z-nartami)

## Od wyszukania sprzętu do wyboru terminu

Strona [`/home`](../SportRental.Client/Pages/Home.razor) działa także przed uruchomieniem interaktywnych komponentów. Wyszukiwarka kieruje do katalogu, a skróty otwierają odpowiednią kategorię.

![Wyszukiwanie sprzętu i skróty do czterech dyscyplin](screenshots/01-hero-marketplace-light.png)

### Katalog

Na ekranie poniżej klient wybrał dzień od 09:00 do 17:00. Widać cenę za jedną sztukę na cały okres, stan w wybranym terminie i adres punktu odbioru. W sekcji **Więcej filtrów** wybierz **Najtaniej za termin**, aby uwzględnić stawki sezonowe. Po usunięciu dat lista wraca do sortowania po cenie dziennej. Na telefonie przycisk **Pokaż wyniki** zamyka filtry i ustawia fokus przy liczbie ofert.

Po wyborze dat nagłówek pokazuje koszt najtańszej dostępnej pozycji za **cały termin**, gdy lista pozwala to ustalić. Jeżeli wyświetla się tylko część ofert, przycisk **Pokaż najtańszą ofertę** przełącza kolejność i wraca na pierwszą stronę. Zdjęcia dostarczone przez wypożyczalnię mają pierwszeństwo. Widoczne w przykładzie grafiki zastępcze noszą etykietę **Ilustracja**.

| Jasny motyw | Ciemny motyw |
| --- | --- |
| [![Katalog w jasnym motywie](screenshots/02-catalog-marketplace-light.png)](screenshots/02-catalog-marketplace-light.png) | [![Katalog w ciemnym motywie](screenshots/03-catalog-marketplace-dark.png)](screenshots/03-catalog-marketplace-dark.png) |

### Szczegóły oferty

Klient wybiera narty na trzy godziny, od 9:00 do 12:00. Stawka godzinowa daje **120 zł**. Taryfa dzienna na ten sam termin kosztuje **115 zł**. Jednym kliknięciem można zaoszczędzić 5 zł bez zmiany godzin odbioru i zwrotu.

![Narty na trzy godziny, porównanie taryf i trzy dostępne propozycje](screenshots/11-product-availability.png)

### Następny wolny termin

Jedyna para nart jest już w koszyku pierwszego klienta. Drugi chce jeździć w tych samych godzinach, od 9 do 12. Widzi, że następnego dnia może odebrać ten sam model za **120 zł w taryfie godzinowej**. Po wybraniu **Sprawdź ten termin** aplikacja ponownie sprawdza ofertę. Narty nadal może zarezerwować ktoś inny.

![Narty zajęte 26 grudnia i propozycja na 27 grudnia w tych samych godzinach](screenshots/31-next-window.png)

[Wypróbuj ten scenariusz w dwóch sesjach](QUICKSTART.md#pierwsza-wycena) · [Sprawdź, jak serwer wybiera datę](../SportRental.Admin/Services/NextRentalWindow.cs)

### Od produktu do płatności

Na karcie nart widać też dostępny rower. Po przejściu do jego oferty klient zachowuje termin i taryfę godzinową. Trzy godziny po 34 zł dają **102 zł za wynajem**. Depozyt **30,60 zł** jest zwrotny. Koszyk pokazuje, ile klient płaci online, a ile przy odbiorze.

| Koszyk | Dane zamawiającego | Warunki i depozyt |
| :---: | :---: | :---: |
| <img src="screenshots/20-mobile-cart.png" alt="Rower na trzy godziny i ważność blokady" width="270" /> | <img src="screenshots/21-mobile-checkout.png" alt="Kwota do zapłaty przy odbiorze i dane kontaktowe" width="270" /> | <img src="screenshots/22-mobile-summary.png" alt="Warunki wypożyczalni, miejsce na kod i kwota depozytu" width="270" /> |

Produkty z tego samego punktu mają wspólne godziny i taryfę. Każdy punkt może mieć inny termin. Z koszyka można wrócić prosto na kartę sprzętu z wybranymi godzinami. Przy przełączeniu taryfy wynajem od 9 do 11:30 kończy się nadal o 11:30. Rozliczenie godzinowe obejmuje trzy rozpoczęte godziny. Po powrocie z płatności koszyk zachowuje sprzęt dodany później w drugiej karcie.

### Telefon i mapa

| Wyszukiwarka | Oferty na wybrany termin |
| --- | --- |
| <img src="screenshots/13-mobile-search-dark.png" alt="Wyszukiwarka mobilna" width="300" /> | <img src="screenshots/10-mobile-marketplace-dark.png" alt="Lista dostępnych ofert na telefonie" width="300" /> |

Na [mapie](../SportRental.Client/Pages/Map.razor) klient szuka roweru na dwa dni. W Gdyni zapłaci 150 zł za rower miejski, a w Zakopanem 290 zł za rower górski. Kliknięcie znacznika otwiera kartę punktu. Przycisk **Zobacz ofertę** przenosi do odpowiedniej wypożyczalni z zachowaniem terminu i filtrów.

![Mapa Polski z ceną za dwa dni przy znacznikach Gdyni i Zakopanego oraz ofertami obu wypożyczalni](screenshots/04-map-locations-light.png)

Na telefonie mapa znajduje się nad listą. Można przejść od razu do wyników, wybrać punkt klawiaturą albo zawęzić obszar do określonej odległości. Gdy kilka wypożyczalni ma ten sam adres, wspólny znacznik otwiera listę wyboru.

<details>
<summary>Zobacz mapę i obie ceny w ciemnym motywie na telefonie</summary>

<img src="screenshots/33-map-mobile-dark.png" width="330" alt="Dwie oferty na mapie i uporządkowane według ceny karty punktów odbioru w telefonie." />

</details>

[Porównaj rowery lokalnie](QUICKSTART.md#dwa-rowery-jeden-weekend) · [Dostępność i ceny w API](../doc/API_DOCUMENTATION.md#jak-porównać-mapę-z-katalogiem) · [Jak powstał schemat Polski](../doc/OFFLINE_MAP.md)

## Moje wynajmy

Dwie wypożyczalnie, jedna płatność. W tym przykładzie sprzęt z pierwszego punktu kosztuje 140 zł, a z drugiego 135 zł. Stanowiska mają różne godziny odbioru. Łączna wartość wynajmu to **275 zł**, a depozyt początkowy wynosi **82,50 zł**.

![Dwie rezerwacje przypisane do jednego zamówienia z osobnymi kwotami i terminami](screenshots/23-orders.png)

Wpisz nazwę sprzętu, miasto, numer zamówienia lub kod odbioru. Gdy filtr pokazuje tylko część rezerwacji, wybierz **Pokaż całe zamówienie**, aby zobaczyć pełne kwoty. **Powrót do listy** zachowuje filtry i numer strony.

### Karta odbioru

Pracownikowi wystarczy podać krótki kod z telefonu. Obok niego znajdziesz adres, termin odbioru i zwrotu. W szczegółach widać też wartość sprzętu w zamówieniu, rozliczenie depozytu, kontakt do punktu i umowę, gdy jest już dostępna.

| Wynajmy na telefonie | Kod i termin w ciemnym motywie |
| :---: | :---: |
| <img src="screenshots/25-mobile-orders.png" width="300" alt="Wyszukiwanie i filtrowanie rezerwacji na telefonie" /> | <img src="screenshots/26-mobile-pickup.png" width="300" alt="Kod odbioru, adres, godziny i rozbicie ceny nart oraz kasku" /> |

![Szczegóły rezerwacji z kodem, cenami, depozytem, danymi punktu i możliwością pobrania terminu](screenshots/24-pickup.png)

Przycisk **Dodaj do kalendarza (.ics)** zapisuje termin w pliku z przypomnieniami 30 minut przed odbiorem i zwrotem, jeżeli chwila przypomnienia jeszcze nie minęła. To jednorazowa kopia. Po zmianie rezerwacji trzeba poprawić wpis w kalendarzu. Po zakończonym wynajmie można sprawdzić nowy termin dostępnego sprzętu.

Widoki historii i karty odbioru pokazują działający interfejs z przykładową odpowiedzią o zamówieniu podaną przez test przeglądarkowy. [Testy serwera z PostgreSQL](../SportRental.Admin.Tests/Integration/CustomerRentalHistoryPostgresTests.cs) osobno sprawdzają grupowanie, kwoty i warunki anulowania. [Test kalendarza](../SportRental.Client.Tests/Pages/RentalCalendarTests.cs) obejmuje zmianę czasu w Polsce.

### Profil klienta

Joanna wypożycza sprzęt czasem dla firmy, a czasem dla siebie. W **Moich danych** może zapisać nazwę firmy i NIP. Przy każdym zamówieniu wybiera, na kogo wystawić fakturę. Prywatny wynajem pozostawia zapisane dane firmy na następny raz.

| Komputer | Telefon |
| :---: | :---: |
| [![Kontakt, dane do faktury na firmę i numer dokumentu](screenshots/27-profile.png)](screenshots/27-profile.png) | <img src="screenshots/28-mobile-profile.png" width="225" alt="Profil klienta w ciemnym motywie na telefonie" /> |

Jeśli Joanna zmieni numer telefonu w jednej karcie, zapis ze starszego formularza w drugiej karcie zatrzyma się. Jej poprawki pozostaną widoczne do chwili wybrania **Wczytaj aktualny profil**. [Scenariusz przeglądarkowy](../tests/e2e/specs/customer-profile.spec.ts) sprawdza też, które dane ostatecznie trafiły do bazy.

## Od rezerwacji do zwrotu

Na stronie [`/`](../SportRental.Admin/Components/Pages/Home.razor) można wejść do panelu, założyć konto wypożyczalni lub otworzyć demonstrację z gotowymi danymi.

![Strona startowa partnera z wejściem do wersji demonstracyjnej](screenshots/12-partner-landing.png)

### Plan dnia

Każdy wpis na osi czasu otwiera konkretny wynajem. Alerty zawężają listę do zaległych zwrotów, brakujących umów lub opłat. Kliknięcie kwoty pokazuje rezerwacje, z których się składa. Plan uwzględnia wartość dzisiejszych odbiorów, a wpływy zależą od terminu płatności.

| Widok właściciela | Widok nocny |
| --- | --- |
| ![Wydania, zwroty, płatności i oś czasu](screenshots/05-partner-dashboard-light.png) | ![Pulpit w ciemnym motywie](screenshots/06-partner-dashboard-dark.png) |

### Lista wynajmów

Na jednym ekranie widać nazwisko klienta, sprzęt, godziny odbioru i zwrotu, cenę i pozostałe saldo. Pracownik może od razu zarejestrować wpłatę lub przejść do wydania albo zwrotu. **Szczegóły** otwierają etapy wynajmu, dokumenty i wysyłkę wiadomości.

![Pięć wynajmów widocznych jednocześnie na ekranie komputera](screenshots/16-partner-rentals.png)

### Obsługa przy ladzie

Na przykładzie poniżej klient wypożycza dwa rowery na trzy godziny. Stawka 17 zł za godzinę daje 102 zł. Pracownik uzgadnia cenę 95 zł, która pozostaje widoczna przy zapisie i po ponownym otwarciu formularza.

| Dzień pracy | Cena indywidualna |
| --- | --- |
| <img src="screenshots/14-mobile-partner-dashboard.png" alt="Plan dnia na ekranie telefonu" width="300" /> | <img src="screenshots/15-mobile-hourly-rental.png" alt="Rozliczenie wynajmu dwóch rowerów na trzy godziny" width="300" /> |

[Reguły wydania i rozliczenia](../doc/adr/0007-panel-wypozyczalni.md) · [Test przeglądarkowy z kontrolą zapisu w PostgreSQL](../tests/e2e/specs/partner-booking.spec.ts)

### Wydanie i zwrot

| Wynajmy na telefonie | Kolejka zwrotów według terminu |
| --- | --- |
| <img src="screenshots/18-mobile-register.png" width="300" alt="Wydanie sprzętu i rozwijane szczegóły na telefonie" /> | <img src="screenshots/19-mobile-returns.png" width="300" alt="Lista zwrotów z nazwą sprzętu i godziną" /> |

Historia obejmuje wydania i zwroty z ostatnich 30 dni. Na poniższym ekranie widać, który rower otrzymał klient. Numer otwiera tę samą rezerwację w panelu.

![Historia wydań i zwrotów z wpisem o rowerze](screenshots/17-equipment-history.png)

### Rezerwacje i dokumenty

W piątek wypożyczalnia ma **siedem wynajmów**, w tym dwa odbiory i trzy zwroty. Dwa pozostałe obejmują cały dzień. Wybierz **Plan dnia** albo kliknij datę w widoku miesiąca, aby zobaczyć także te dłuższe rezerwacje. Z każdej pozycji można przejść do wynajmu.

![Plan piątku. Siedem wynajmów, dwa wydania i trzy zwroty z godzinami i kwotami](screenshots/30-day-detail.png)

| Kalendarz | Rozliczenia |
| --- | --- |
| ![Rezerwacje i kanał iCal](screenshots/07-heron-calendar-ical-light.png) | ![Płatności, faktury i dokumenty KSeF](screenshots/08-invoices-ksef-fa3-light.png) |

Kalendarz pokazuje rezerwacje punktu. Na zrzucie zasłoniliśmy adres subskrypcji iCal. W widoku płatności pracownik może sprawdzić rozliczenia i przejść do dokumentów. Procedurę wydania i zwrotu przedstawia [instrukcja wypożyczalni](sportrental-instrukcja-wypozyczalnia.md).

### Ustawienia asystenta

Właściciel widzi, ile pozostało z obu budżetów. Wybiera propozycje do sprawdzenia lub automatyczne wykonywanie czynności. Karta **Aktywny tryb zapisu** pokazuje bieżące ustawienie do czasu zapisania zmian. [Instrukcja dla właściciela](sportrental-instrukcja-wypozyczalnia.md#asystent) opisuje limity i możliwość cofnięcia ostatniego zapisu.

![Koszty i limity asystenta w panelu partnera](screenshots/09-ai-assistant-budgets-light.png)

[Scenariusz rezerwacji w dwóch przeglądarkach](../tests/e2e/specs/public-marketplace.spec.ts) · [Testy strony startowej i wyboru terminu](../tests/e2e/specs/catalog-dates.spec.ts) · [Testy dostępności](../tests/e2e/specs/a11y.spec.ts)

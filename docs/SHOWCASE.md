# RentSpot w praktyce

[Powrót do repozytorium](../README.md) · [Uruchom aplikację](QUICKSTART.md) · [Opis techniczny](../CASE_STUDY.md)

Poniższe ekrany pokazują przykładowe wypożyczalnie i dane testowe. Nowe zrzuty pochodzą z działającej aplikacji otwartej w Chromium i WebKit. Ilustracje strony głównej i dyscyplin przygotowano z pomocą narzędzia imagegen.

## Od wyszukania sprzętu do wyboru terminu

Strona [`/home`](../SportRental.Client/Pages/Home.razor) działa także przed uruchomieniem interaktywnych komponentów. Wyszukiwarka kieruje do katalogu, a skróty otwierają odpowiednią kategorię.

![Wyszukiwanie sprzętu i skróty do czterech dyscyplin](screenshots/01-hero-marketplace-light.png)

### Katalog

Na ekranie poniżej klient wybrał dzień od 09:00 do 17:00. Widać cenę za jedną sztukę na cały okres, stan w wybranym terminie i adres punktu odbioru. **Więcej filtrów** pozwala zawęzić wyniki do wypożyczalni, wybrać kolejność i podać zakres stawek dziennych.

| Jasny motyw | Ciemny motyw |
| --- | --- |
| [![Katalog w jasnym motywie](screenshots/02-catalog-marketplace-light.png)](screenshots/02-catalog-marketplace-light.png) | [![Katalog w ciemnym motywie](screenshots/03-catalog-marketplace-dark.png)](screenshots/03-catalog-marketplace-dark.png) |

### Szczegóły oferty

Klient wybiera narty na trzy godziny, od 9:00 do 12:00. Stawka godzinowa daje **120 zł**. Taryfa dzienna na ten sam termin kosztuje **115 zł**. Jednym kliknięciem można zaoszczędzić 5 zł bez zmiany godzin odbioru i zwrotu.

![Narty na trzy godziny, porównanie taryf i trzy dostępne propozycje](screenshots/11-product-availability.png)

### Od produktu do płatności

Na karcie nart widać też dostępny rower. Po przejściu do jego oferty klient zachowuje termin i taryfę godzinową. Trzy godziny po 34 zł dają **102 zł za wynajem**. Depozyt **30,60 zł** jest zwrotny. Koszyk pokazuje, ile klient płaci online, a ile przy odbiorze.

| Koszyk | Dane zamawiającego | Warunki i depozyt |
| :---: | :---: | :---: |
| <img src="screenshots/20-mobile-cart.png" alt="Rower na trzy godziny i ważność blokady" width="270" /> | <img src="screenshots/21-mobile-checkout.png" alt="Kwota do zapłaty przy odbiorze i dane kontaktowe" width="270" /> | <img src="screenshots/22-mobile-summary.png" alt="Warunki wypożyczalni, miejsce na kod i kwota depozytu" width="270" /> |

Produkty z tego samego punktu mają wspólne godziny i taryfę. Każdy punkt może mieć inny termin. Po powrocie z płatności koszyk zachowuje sprzęt dodany później w drugiej karcie.

### Telefon i mapa

| Wyszukiwarka | Oferty na wybrany termin |
| --- | --- |
| <img src="screenshots/13-mobile-search-dark.png" alt="Wyszukiwarka mobilna" width="300" /> | <img src="screenshots/10-mobile-marketplace-dark.png" alt="Lista dostępnych ofert na telefonie" width="300" /> |

Z [mapy punktów odbioru](../SportRental.Client/Pages/Map.razor) można przejść do oferty konkretnej wypożyczalni.

![Mapa wypożyczalni](screenshots/04-map-locations-light.png)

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

| Kalendarz | Rozliczenia |
| --- | --- |
| ![Rezerwacje i kanał iCal](screenshots/07-heron-calendar-ical-light.png) | ![Płatności, faktury i dokumenty KSeF](screenshots/08-invoices-ksef-fa3-light.png) |

Kalendarz pokazuje rezerwacje punktu. Na zrzucie zasłoniliśmy adres subskrypcji iCal. W widoku płatności pracownik może sprawdzić rozliczenia i przejść do dokumentów. Procedurę wydania i zwrotu przedstawia [instrukcja wypożyczalni](sportrental-instrukcja-wypozyczalnia.md).

### Ustawienia asystenta

Właściciel wybiera sposób obsługi zmian oraz ustala budżet. Ustawienia są odrębne dla każdej wypożyczalni. [Opis integracji Ziarno](../doc/adr/0005-production-ai-guardrails-and-postgres-budgets.md) zawiera szczegóły techniczne.

![Koszty i limity asystenta w panelu partnera](screenshots/09-ai-assistant-budgets-light.png)

[Scenariusz rezerwacji w dwóch przeglądarkach](../tests/e2e/specs/public-marketplace.spec.ts) · [Testy strony startowej i wyboru terminu](../tests/e2e/specs/catalog-dates.spec.ts) · [Testy dostępności](../tests/e2e/specs/a11y.spec.ts)

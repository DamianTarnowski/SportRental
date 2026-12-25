# ADR-0007. Stan magazynu, wydanie sprzętu i rozliczenia w panelu

**Stan** · przyjęta w kodzie

**Powiązana decyzja** · [ADR-0006 o dostępności i płatnościach](0006-availability-and-checkout.md)

## Dlaczego rozdzielamy termin rezerwacji i faktyczne wydanie

Wypożyczalnia ma dwa rowery tego samego modelu. Pierwszy nadal jest u klienta po terminie zwrotu. Drugi został wydany przed planowaną godziną rozpoczęcia. W tej chwili nie można wydać kolejnego roweru. W przyszłym tygodniu sklep nadal może przyjąć rezerwację, jeżeli w tym terminie ma wolne egzemplarze.

| Pytanie | Reguła | Kod |
| --- | --- | --- |
| Co można wydać teraz? | Od dostępnej liczby sztuk odejmujemy sprzęt wydany, pozostałe bieżące rezerwacje i niewygasłe blokady. Dla sprzętu wydanego bierzemy większą z dwóch wartości, licznika magazynowego i liczby sztuk na otwartych wydaniach. | [CurrentInventory](../../SportRental.Admin/Services/Guards/CurrentInventory.cs) |
| Czy termin jest dostępny? | Obliczamy maksymalne jednoczesne zajęcie. Wcześniejsze wydanie przesuwa początek zajętości. Jeśli termin zwrotu minął, faktycznie wydana sztuka pozostaje zajęta do chwili sprawdzenia. | [InventoryAvailability](../../SportRental.Admin/Services/Guards/InventoryAvailability.cs) |
| Czy wolno przekazać sprzęt klientowi? | W transakcji blokujemy produkty w kolejności identyfikatorów. Pomijamy rezerwację obsługiwanego klienta i sprawdzamy pozostałe zobowiązania, również w przedziale od wcześniejszego wydania do umówionego odbioru. | [StockCustody](../../SportRental.Admin/Services/Guards/StockCustody.cs) |

Pracownik zapisujący formularz dostaje odmowę, jeśli od otwarcia zmieniły się rozliczenie, status lub pozycje wynajmu. Każda próba po konflikcie transakcyjnym porównuje pierwotny zapis z bieżącym stanem bazy. Po wydaniu można zmienić termin zwrotu i rozliczenie. Tożsamość klienta, początek i ilości wydanych produktów są wtedy zachowane. Zapis bez zmian nie generuje ponownie umowy ani wiadomości.

- [Zapis wynajmu](../../SportRental.Admin/Services/Rentals/CounterRentalWriter.cs) · [Testy współbieżności](../../SportRental.Admin.Tests/Integration/CounterRentalWriterPostgresTests.cs)
- [Stawki pozycji i indywidualna cena](../../SportRental.Admin/Services/Rentals/RentalDraftPricing.cs) · [Testy odtwarzania stawek](../../SportRental.Admin.Tests/Services/Rentals/RentalDraftPricingTests.cs)

## Jak pracować z kolejką

Na [liście wynajmów](../../SportRental.Admin/Components/Shared/RentalRegisterItem.razor) pracownik widzi klienta, sprzęt, termin, saldo i czynność wynikającą z etapu obsługi. Rozwinięcie szczegółów udostępnia przebieg, umowę i rozliczenia. Po przejściu z pulpitu do jednego wynajmu szczegóły otwierają się automatycznie.

[Wydania i zwroty](../../SportRental.Admin/Services/Rentals/EquipmentQueue.cs) mają wspólną wyszukiwarkę. Na początku kolejki wydań są rezerwacje z umową i opłaconym najmem. Zwroty są uporządkowane według terminu. W historii decyduje ostatnie rzeczywiste wydanie lub przyjęcie zwrotu. Obejmuje ona dziś i poprzednie 29 dni kalendarzowych w Polsce. Przykładowo umowa sprzed pięciu miesięcy z dzisiejszym zwrotem trafi na dzisiejszą listę. Filtr najmu albo sprzętu działa w każdej z trzech zakładek.

[Pełny scenariusz](../../tests/e2e/specs/full-lifecycle.spec.ts) śledzi ten sam identyfikator od utworzenia rezerwacji do rozliczenia zwrotu. Po zapisie, płatności, wydaniu i zwrocie test odczytuje stan z bazy i sprawdza liczbę wydanych sztuk.

## Jak czytać kwoty na pulpicie

Plan dnia sumuje wartość wynajmów z odbiorem danego dnia. Wpływy zależą od dat pobrania pieniędzy. Przykładowo umowa za 100 zł, z zaliczką 30 zł wpłaconą wczoraj i dopłatą 70 zł dzisiaj, dodaje do dzisiejszych wpływów 70 zł. Wszystkie granice dni i miesięcy ustalamy w strefie `Europe/Warsaw`.

- W starszych zapisach poza zamówieniami marketplace `DepositPaidAtUtc` wyznacza datę zaliczki zawartej w `PaidAmount`.
- W zamówieniu powiązanym przez `MarketplaceOrderId` zwrotna kaucja jest osobna. Wykorzystanie vouchera rozliczamy według `RedeemedAtUtc`, a pozostałą część opłaty za wynajem według `PaidAtUtc`. Kwota uwzględnionych wpłat nie przekracza ceny wynajmu.
- Kontrola przed wydaniem sprawdza zapłatę za wynajem. Widok należności uwzględnia też szkodę pomniejszoną o zatrzymaną kaucję. Oznaczenie wpłaty za wynajem zachowuje nierozliczoną szkodę.
- Przy równoczesnej obsłudze przez dwóch pracowników pierwszy zapis wpłaty zmienia stan, a drugi dostaje informację o potrzebie ponownego odczytu salda.

[Obliczanie wpływów](../../SportRental.Admin/Services/Reports/RentalCashFlow.cs) · [Rozliczanie wpłaty](../../SportRental.Admin/Services/Rentals/CounterPayment.cs) · [Testy na PostgreSQL](../../SportRental.Admin.Tests/Integration/PaymentRegisterPostgresTests.cs)

## Jak rozliczamy szkodę

Przy przyjęciu sprzętu zapisujemy część kaucji faktycznie przeznaczoną na szkodę w `DepositAppliedToDamage`. Sama wysokość wymaganej kaucji nie świadczy o jej pobraniu. Dla wcześniejszych zwrotów [RentalCredit](../../SportRental.Admin/Services/Guards/RentalCredit.cs) ustala pokrytą kwotę na podstawie zapisanych wpłat, statusu i kwoty oddanej klientowi.

Po zakończeniu wynajmu pracownik może zaksięgować w punkcie jedną wpłatę na całą pozostałą różnicę. [DamageSettlement](../../SportRental.Admin/Services/Rentals/DamageSettlement.cs) porównuje pokazane saldo z aktualnym stanem wynajmu. Wpis i ślad w historii operacji trafiają do jednej transakcji. Cofnięcie wymaga identyfikatora tej samej wpłaty. Drugi pracownik ze starszym widokiem nie może anulować nowej wpłaty nawet przy identycznej kwocie.

Wpłata za szkodę pozostaje osobna. Wskaźniki wpływów z wynajmu, cena usługi i faktura zachowują dotychczasowe wartości. **Dopłaty za szkody** i **Zwroty w toku** zawężają listę według rodzaju sprawy. Ich liczników nie dodajemy do liczby opłaconych, oczekujących ani zaległych.

[Przykład z kaucją 60 zł](../../docs/sportrental-instrukcja-wypozyczalnia.md#szkoda-większa-niż-kaucja) · [Testy współbieżności](../../SportRental.Admin.Tests/Integration/PaymentRegisterPostgresTests.Damage.cs) · [Zwroty online](0008-zwroty.md)

## Plan wybranego dnia

[ScheduleDay](../../SportRental.Admin/Services/Rentals/ScheduleDay.cs) pobiera w jednym zapytaniu dane o wynajmach, wydaniach, zwrotach, umowach i należnościach. Zwrócenie sprzętu o północy pojawia się na liście zwrotów nowego dnia. Dla rezerwacji liczymy wolne sztuki już od tej samej chwili. [Testy kalendarza](../../SportRental.Admin.Tests/Integration/ScheduleDayPostgresTests.cs) obejmują dni trwające 23 i 25 godzin.

## Jak działają listy

Każda lista ogranicza dane do odpowiedniego zakresu przed podziałem wyników na strony. Numer wynajmu, numer umowy, nazwisko i kod sprzętu można wyszukać niezależnie od wieku rezerwacji. Eksport klientów wybiera wszystkie wiersze odpowiadające filtrowi. Nowe zapytanie zastępuje wcześniejszy odczyt nawet wtedy, gdy poprzednia odpowiedź przyszła później.

[Scenariusz pracownika](../../tests/e2e/specs/partner-booking.spec.ts) · [Kalendarz i nawigacja](../../tests/e2e/specs/partner-navigation.spec.ts) · [Eksport klientów](../../SportRental.Admin.Tests/Integration/CustomerDirectoryPostgresTests.cs)

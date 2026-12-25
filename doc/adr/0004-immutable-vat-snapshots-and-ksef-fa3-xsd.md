# ADR-0004. Wystawienie faktury i powtórny eksport FA(3)

**Decyzja przyjęta w 2026 r.** · [Spis decyzji](README.md) · [API](../API_DOCUMENTATION.md)

## Co powinno pozostać bez zmian

Po wystawieniu faktury klient może zmienić dane firmy. Pracownik może także przedłużyć wynajem, zmienić nazwę sprzętu lub skorygować sposób rozliczenia. Ponowne pobranie dokumentu powinno pokazać pozycje, kwoty i daty zapisane w chwili wystawienia. Sam plik PDF może uzyskać później numer KSeF.

## Numer i granica transakcji

[InvoiceService](../../SportRental.Admin/Services/InvoiceService.cs) w transakcji PostgreSQL blokuje wiersz wynajmu przez `SELECT … FOR UPDATE`. Dzięki temu przy równoczesnej edycji czeka na wynik zapisu. Następnie odczytuje wynajem, sprzęt i dane stron, sprawdza status oraz szuka wystawionej już faktury. Blokada samego generatora numerów nie koordynowała edycji wynajmu z wystawieniem dokumentu.

Dla istniejącej faktury ponowne żądanie zwraca dotychczasowy dokument. Dla nowej atomowe `INSERT … ON CONFLICT … RETURNING` na `InvoiceCounters` przydziela numer `FV/RRRR/NNNN` w obrębie wypożyczalni i roku. Rok wystawienia i termin płatności wynikają z czasu w Polsce. Zapis licznika i faktury zatwierdzamy razem. Indeksy unikalne obejmują pary wypożyczalni z numerem i z wynajmem.

Przy braku licznika albo jego zaniżonej wartości liczy się najwyższy numer z cyfrową końcówką w danej serii. Jeśli w rejestrze znajdują się numery 0001, 0003 oraz anulowany 0008, kolejnym numerem będzie 0009. Oddzielne serie i inne formaty pozostają bez zmian.

[Indeks serii](../../SportRental.Infrastructure/Migrations/20261225085614_FreezeInvoiceRental.cs) porządkuje numery liczbowo, również po przekroczeniu 9999. [Próba na 60 003 przykładowych wierszach](../../scripts/qa/measure-invoice-series.sql) korzysta z tabeli tymczasowej. W PostgreSQL 17 odczyt ostatniego numeru wymagał jednego wiersza z indeksu. Referencyjne `MAX` z wyrażeniem regularnym skanowało całą tabelę. Ten pomiar obejmuje tylko wybór ostatniego numeru.

## Co zapisujemy

| Dane | Zapis przy wystawieniu | Wykorzystanie |
| --- | --- | --- |
| Sprzedawca i nabywca | Pola `Seller*` i `Buyer*` na fakturze. Dla zamówienia z katalogu wybór nabywcy pochodzi z [danych zamówienia](../../SportRental.Admin/Payments/CheckoutBuyer.cs). | PDF i XML, dane nabywcy również w CSV. |
| Okres usługi i pozycje | [InvoiceRentalSnapshot](../../SportRental.Infrastructure/Domain/InvoiceRentalSnapshot.cs) z datami, nazwami, liczbami sztuk i pierwotnymi sumami pozycji. | Opis usługi w PDF, data zakończenia i wiersze FA(3). |
| Metoda i czas wpłaty | Wartości z chwili wystawienia wewnątrz tego samego zapisu. | Metoda w rejestrze CSV i data wpłaty w XML dla dokumentu oznaczonego jako opłacony. |
| Kwoty dokumentu | Netto, VAT, brutto i oznaczenie stawki. | Sumy dokumentu oraz podział między pozycje po rabacie. |

[Migracja FreezeInvoiceRental](../../SportRental.Infrastructure/Migrations/20261225085614_FreezeInvoiceRental.cs) dodaje opcjonalną kolumnę `Invoices.RentalSnapshot`. Wcześniejsze dokumenty nadal korzystają z danych powiązanego wynajmu w zakresie, którego dawniej nie zapisywano. Migracja pozostawia te pola puste. Nie da się na tej podstawie ustalić pierwotnej nazwy zmienionego produktu.

## Zaokrąglenia

Po dużym rabacie cztery pozycje o wartościach 300, 300, 300 i 1 zł mogą łącznie kosztować 1,01 zł. Niezależne zaokrąglenie trzech pierwszych do 34 gr każdej zużyłoby 1,02 zł. Dla ostatniej pozycji pozostałby ujemny grosz.

[Eksport FA(3)](../../SportRental.Admin/Services/Invoices/KsefInvoiceExportService.cs) zaokrągla narastające udziały w kwocie brutto. Kwota wiersza jest różnicą kolejnych sum. Analogicznie dzielimy netto według przydzielonych kwot brutto i obliczamy VAT jako różnicę. Gdy zaokrąglona cena jednostkowa pomnożona przez liczbę sztuk nie odtwarza wartości wiersza, opis usługi zachowuje liczbę sztuk.

## Przekazanie do KSeF

Wysyłka do operatora odbywa się poza transakcją wystawienia. [KsefSubmissionService](../../SportRental.Admin/Services/Invoices/Ksef/KsefSubmissionService.cs) obsługuje sesję, sprawdzenie statusu, numer KSeF i prywatne archiwum UPO. Konfiguracja należy do wypożyczalni. Tryb demonstracyjny nie pozwala na rzeczywistą wysyłkę. Ścieżka `GET /api/invoices/{id}/ksef-upo` służy do pobrania potwierdzenia.

## Dowody w kodzie

- [Historia faktury i blokada wynajmu](../../SportRental.Admin.Tests/Integration/InvoiceHistoryPostgresTests.cs) obejmuje zmianę produktu, dat i danych stron, identyczność XML i CSV po edycji, treść opisu PDF, zmianę roku i równoczesne anulowanie.
- [Rozbicie kwot na pozycje](../../SportRental.Admin.Tests/Services/Invoices/InvoiceAllocationTests.cs) sprawdza, czy suma wierszy zgadza się z dokumentem i czy rabat nie prowadzi do ujemnej wartości ostatniej pozycji.
- [Równoczesne wystawienie dla jednego wynajmu](../../SportRental.Admin.Tests/Integration/Etap18ReviewHardeningPostgresTests.cs) oraz [numeracja dla różnych wynajmów](../../SportRental.Admin.Tests/Integration/Etap8ProductionReadinessPostgresTests.cs) działają na PostgreSQL.
- [Walidacja FA(3)](../../SportRental.Admin.Tests/Security/PublicRepositoryHygieneAndDocsIntegrityTests.cs) używa czterech lokalnych [plików XSD](../../SportRental.Admin.Tests/Schemas/KSeF) w wersji `1-0E`. [Osobna próba w środowisku testowym KSeF](../../SportRental.Admin.Tests/Integration/KsefLiveSandboxTests.cs) wymaga konfiguracji usługi i pozostaje poza bramką deterministyczną.

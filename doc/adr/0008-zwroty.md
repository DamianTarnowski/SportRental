# ADR-0008. Zwroty pieniędzy po przerwaniu połączenia

**Przyjęto 25 grudnia 2026 r.** · [Spis decyzji](README.md) · [Płatności przy rezerwacji](0006-availability-and-checkout.md)

## Problem

Klient anuluje rezerwację w telefonie. W tej samej chwili pracownik w panelu otwiera zwrot kaucji. Jedna płatność w Stripe może obejmować kilka wypożyczalni, więc powtórny zwrot dla pierwszego punktu mógłby uszczuplić kwotę należną drugiemu. Po utracie odpowiedzi operatora nie wiadomo jeszcze, czy doszło do przelewu.

## Co zwracamy

[RefundQuote](../../SportRental.Admin/Services/Rentals/RefundQuote.cs) oblicza osobno opłatę za wynajem i pobraną kaucję. Jeżeli z ceny 100 zł voucher pokrył 35 zł, a klient wpłacił 65 zł, pracownik może cofnąć wpłatę 65 zł. Wykorzystane 35 zł pozostaje przy wynajmie. Zwrot kaucji wymaga wyboru kaucji. Anulowanie rezerwacji przywraca wykorzystaną wartość vouchera zgodnie z regułami rozliczenia.

Panel wysyła zapamiętane warunki razem z wyborem pracownika. Zmiana kwoty, statusu lub źródła pieniędzy powoduje odmowę i ponowny odczyt. Wpłaty zarejestrowane w punkcie rozlicza pracownik po przekazaniu klientowi pieniędzy.

## Trzy etapy zwrotu online

1. **Rezerwacja operacji.** [RentalRefunds](../../SportRental.Admin/Services/Rentals/RentalRefunds.cs) na krótko blokuje wiersz wynajmu w PostgreSQL. Porównuje warunki i zapisuje [PendingRentalRefund](../../SportRental.Infrastructure/Domain/PendingRentalRefund.cs). Operacja ma stałe `OperationId`, kwotę i źródło płatności. Każda próba ma osobne `AttemptId`. Przy zwrocie sprzętu zachowujemy też stan, notatkę, potrącenie i ocenę. Blokada wiersza kończy się przed wywołaniem sieciowym.
2. **Odpowiedź operatora.** [Adapter Stripe](../../SportRental.Admin/Payments/StripePaymentGateway.Refunds.cs) przekazuje identyfikator operacji w kluczu idempotencji i metadanych `rentspot_refund`. Sprawdza płatność, walutę, kwotę, powiązanie ze zleceniem i [status zwrotu](https://docs.stripe.com/api/refunds/object). Potwierdzeniem jest dopiero `succeeded`. Ostateczna odmowa kończy próbę i pozwala rozpocząć nową operację. Niepewny wynik zachowuje rezerwację.
3. **Zapis rozliczenia.** [RentalLifecycleService](../../SportRental.Admin/Services/Rentals/RentalLifecycleService.cs) ponownie sprawdza numer próby. Tylko bieżąca próba może rozliczyć wynajem i usunąć znacznik w tej samej transakcji. Przy zwrocie sprzętu obejmuje to również zwolnienie sztuk, aktualizację zamówienia i zapis oceny.

## Co zrobić po przerwie

W panelu **Płatności** odszukaj wynajem i wybierz **Dokończ zwrot**. Przed kolejną próbą odczekaj 90 sekund. [Wznowienie](../../SportRental.Admin/Services/Rentals/RentalLifecycleService.Recovery.cs) odczytuje z bazy pierwotną czynność i warunki. Może dokończyć anulowanie rezerwacji, przyjęcie sprzętu albo rozliczenie z panelu. Obecna wersja wymaga działania użytkownika po przerwaniu operacji.

| Stan | Zachowanie aplikacji |
| --- | --- |
| Zapisany identyfikator zwrotu | Pobiera aktualny stan od operatora. |
| Brak identyfikatora po utracie odpowiedzi | Przeszukuje strony zwrotów przypisanych do tej płatności po `rentspot_refund`. |
| Nadal brak potwierdzenia, minęło mniej niż 23 godziny | Może ponowić żądanie z tym samym kluczem i kwotą. |
| Minęły co najmniej 23 godziny | Sprawdza wyłącznie stan u operatora. Nie zleca kolejnego przelewu. |

Jeżeli brakuje potwierdzenia po tym czasie, sprawdź płatność i historię żądań w panelu operatora. Numer sprawy w RentSpot stanowi końcową część `rentspot_refund`. W razie wątpliwości ustal wynik z pomocą Stripe. Zapisany później zwrot można odnaleźć przez ponowne sprawdzenie. Gdy nie da się ustalić wyniku, pozostaw sprawę do indywidualnego uzgodnienia z obsługą techniczną. Nie usuwaj znacznika i nie zlecaj osobnego zwrotu na podstawie samego upływu czasu.

Próg 23 godzin zostawia zapas względem [okna powtarzania operacji Stripe API v1](https://docs.stripe.com/error-low-level). Odpowiedź po błędzie sieci albo błędzie serwera może wymagać uzgodnienia z operatorem.

## Migracja i testy

[Migracja](../../SportRental.Infrastructure/Migrations/20261225072107_ReserveRentalRefund.cs) dodaje opcjonalną kolumnę `Rentals.PendingRefund` typu `jsonb`. Jej wycofanie zatrzyma się, gdy istnieje otwarte rozliczenie. Przed zmianą wersji sprawdź [listę wdrożeniową](../PRODUCTION_GO_LIVE_CHECKLIST.md).

- [PostgreSQL](../../SportRental.Admin.Tests/Integration/PaymentRegisterPostgresTests.Refunds.cs) sprawdza równoczesne próby, odzyskanie po utracie odpowiedzi, zachowanie danych o uszkodzeniu i pojedyncze zwolnienie sprzętu.
- [Testy adaptera](../../SportRental.Admin.Tests/Payments/StripeRefundReconciliationTests.cs) używają kontrolowanych odpowiedzi metod SDK. Obejmują ponowienia, odmowy i potwierdzenie na kolejnej stronie historii. Nie wykonują operacji na koncie Stripe.
- [Testy API](../../SportRental.Admin.Tests/Api/RentalCancellationRefundTests.cs) sprawdzają wynik anulowania i kwoty na wspólnym zamówieniu.

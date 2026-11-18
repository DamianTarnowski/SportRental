# Instrukcja obsługi panelu wypożyczalni — RentSpot (SportRental)

Praktyczny przewodnik dla właścicieli i pracowników wypożyczalni sprzętu sportowego korzystających z platformy **RentSpot**.

---

## 1. Rejestracja wypożyczalni lub uruchomienie piaskownicy Demo

1. **Nowa wypożyczalnia:** otwórz `/Account/RegisterOwner`, podaj nazwę firmy, e-mail właściciela oraz silne hasło (min. 12 znaków) — system automatycznie utworzy odizolowanego tenanta z domyślnym harmonogramem godzin pracy.
2. **Jednoklikowa piaskownica Demo:** otwórz `/Account/Demo`, aby w kilka sekund uruchomić tymczasową wypożyczalnię demonstracyjną z gotowym katalogiem sprzętu, klientami i wynajmami (w trybie Demo realna wysyłka SMS i e-mail jest zablokowana).

![Panel główny właściciela wypożyczalni](screenshots/05-partner-dashboard-light.png)

---

## 2. Konfiguracja danych firmy, brandingu i płatności (`/admin/company-settings`, `/admin/owner`)

- Uzupełnij **nazwę firmy, NIP, REGON, adres, współrzędne GPS** (widoczne na mapie `/map`) oraz **regulamin wypożyczalni** (dołączany do potwierdzeń i umów PDF).
- Ustaw `AdminEmail` (odbiorca zapytań z formularza kontaktowego z nagłówkiem `Reply-To`) oraz publiczny `Email` recepcji.
- Dobierz kolory marki w próbniku `<MudColorPicker>` z kontrolą kontrastu WCAG 2.1 AA i wgraj logotyp (automatycznie weryfikowany i skalowany przez `SkiaSharp`).
- Opcjonalnie skonfiguruj identyfikator połączonego konta **Stripe Connect Express** (`acct_...`), aby depozyty online (`Karta`, `BLIK`, `Przelewy24`) rozliczały się bezpośrednio na rachunek wypożyczalni.

---

## 3. Katalog sprzętu, cenniki sezonowe i etykiety Code 128 (`/admin/products`, `/admin/pricing-rules`)

- Dodawaj produkty ze stawką **dzienną** oraz opcjonalną stawką **godzinową** (`HourlyPrice`), stanem ilościowym (`AvailableQuantity`) i kadrowanymi zdjęciami (`w400` / `w800` / `w1280`).
- Skorzystaj z **asystenta AI Ziarno** (`GPT-6.1 Sol`) do wygenerowania opisu, kategorii i sugerowanych cen na podstawie nazwy lub zdjęcia sprzętu.
- Zdefiniuj reguły cen sezonowych (`PriceRules` — weekendy, ferie, szczyt sezonu letniego) oraz kody rabatowe (`/admin/discount-codes`) i karty podarunkowe (`/admin/vouchers`).
- Wydrukuj arkusze etykiet z kodami kreskowymi **Code 128** (`Small`, `Medium`, `Large` A4 PDF z osadzonym fontem `Outfit`) do szybkiego wydawania i zwrotu sprzętu skanerem.

---

## 4. Kalendarz rezerwacji i kanał iCal (`/admin/schedule`)

- Przeglądaj obłożenie sprzętu w kalendarzu **Heron.MudCalendar** (widok miesięczny, tygodniowy i dzienny w strefie `Europe/Warsaw`).
- Skopiuj podpisany link subskrypcji **iCal (`.ics`, RFC 5545)** do Google Calendar, Apple Calendar lub Outlooka — w razie potrzeby możesz jednym kliknięciem zrotować klucz subskrypcji, natychmiast unieważniając poprzedni adres.

![Kalendarz obłożenia i subskrypcja iCal](screenshots/07-heron-calendar-ical-light.png)

---

## 5. Obsługa wynajmów, wydań, zwrotów i faktur KSeF FA(3) (`/admin/rentals`, `/admin/equipment`, `/admin/payments`)

1. **Rezerwacja i potwierdzenie:** po złożeniu zamówienia online (lub utworzeniu wynajmu przy ladzie) klient otrzymuje e-mail z umową PDF oraz link potwierdzenia `/confirm/{token}` (SMS + e-mail).
2. **Wydanie sprzętu:** zeskanuj kod kreskowy **Code 128** w `/admin/scanner` lub kliknij *Wydaj sprzęt* — system zaktualizuje stan `HowManyRented` i zapisze godzinę wydania.
3. **Zwrot i rozliczenie kaucji:** przy zwrocie możesz odnotować ewentualną szkodę (`DamageCharge` automatycznie pomniejsza kwotę zwracanej kaucji) lub wykonać zwrot depozytu w Stripe jednym kliknięciem.
4. **Faktury VAT B2B/B2C oraz KSeF FA(3):** wystaw fakturę PDF z zamrożonym snapshotem danych nabywcy (`NIP` dla firm lub `<BrakID>1</BrakID>` dla osób prywatnych) i pobierz ustrukturyzowany plik **XML KSeF FA(3)** lub miesięczny rejestr sprzedaży **CSV**.

![Rozliczenia, faktury VAT i eksport KSeF FA(3)](screenshots/08-invoices-ksef-fa3-light.png)

---

## 6. Asystent AI i kontrola budżetu (`/admin/ai-settings`)

- Boczny asystent czatu i głosu (`GPT-6.1 Sol` + `GPT-6 Luna` Realtime WebRTC) rozumie bieżący ekran (`<ZiarnoPageContext>`) i potrafi wyszukiwać klientów po polskiej odmianie nazwisk oraz numerach telefonów.
- Wybierz tryb zapisu **`Suggest`** (każda zmiana wymaga Twojego zatwierdzenia w oknie podglądu) lub **`AutoExecute`** oraz ustaw dzienny i miesięczny limit kosztów w USD rozliczany w PostgreSQL.

![Ustawienia asystenta AI i budżetów](screenshots/09-ai-assistant-budgets-light.png)

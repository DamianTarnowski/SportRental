# Panel Partnera — Konfiguracja Danych Firmy (`/admin/company-settings`)

Przewodnik po module ustawień podmiotu gospodarczego wypożyczalni (`CompanyInfo` + `Tenant`) dostępnym dla ról `Owner` oraz `SuperAdmin`.

---

## Zakres ustawień w `/admin/company-settings`

Dane skonfigurowane w tym widoku zasilają w czasie rzeczywistym pięć podsystemów platformy:

1. **Umowy najmu PDF (`QuestPDF`):** pełna nazwa prawna, adres siedziby, NIP, REGON, telefon i e-mail kontaktowy oraz treść regulaminu wypożyczalni (`RegulationsText` — z zapisem skrótu SHA-256 zaakceptowanej wersji przy każdym wypożyczeniu).
2. **Faktury VAT B2B/B2C oraz eksport KSeF FA(3) XML (`KsefInvoiceExportService`):** 10-cyfrowy `NIP` sprzedawcy (walidowany sumą kontrolną `PolishNipValidator`), adres oraz dane wystawcy wymagane w węźle `<Podmiot1>` schemy `FA (3) 1-0E`.
3. **Ogólnopolska mapa i wizytówka w Marketplace (`/map`, `/select-tenant`):** współrzędne geograficzne (`Lat`, `Lon`), miasto, kod pocztowy, województwo, godziny otwarcia, opis oraz logotyp wypożyczalni (`POST /api/tenants/{id}/logo`).
4. **Powiadomienia i formularz kontaktowy (`/contact`):** wiadomości z formularza kontaktowego kierowane są priorytetowo na adres operacyjny `AdminEmail` (lub `Email` jako fallback) z nagłówkiem `Reply-To` klienta; przełączniki SMS (`SmsConfirmationEnabled`, `SmsReminderEnabled`, `SmsThanksEnabled`) sterują automatycznymi komunikatami dla danej wypożyczalni.
5. **Rozliczenia Stripe Connect Express i branding:** opcjonalny identyfikator konta połączonego `StripeConnectedAccountId` (`acct_...`), prowizja platformy `PlatformFeePercent` oraz kolory przewodnie marki (`PrimaryColorHex`, `SecondaryColorHex`).

---

## Kluczowe pola modelu `CompanyInfo`

| Pole | Walidacja / Format | Przeznaczenie |
|---|---|---|
| `Name` | Wymagane | Pełna nazwa rejestrowa firmy na umowach PDF i fakturach VAT |
| `NIP` | 10 cyfr (suma kontrolna wag `6-5-7-2-3-4-5-6-7 mod 11`) | Obowiązkowy przy wystawianiu faktur VAT oraz eksporcie **KSeF FA(3) XML** |
| `REGON` | 9 lub 14 cyfr | Wyświetlany w nagłówku umów najmu PDF |
| `LegalForm` | np. `Sp. z o.o.`, `JDG`, `S.C.` | Forma prawna prezentowana w metryce sprzedawcy |
| `Address`, `PostalCode`, `City`, `Voivodeship` | Adres siedziby / punktu wydań | Fasetowe filtrowanie katalogu `/products` oraz sekcja `<Adres>` w KSeF FA(3) |
| `Lat`, `Lon` | Współrzędne WGS84 (np. `54.6081`, `18.8013`) | Pinezka lokalizacji na interaktywnej mapie `/map` oraz sortowanie wg odległości |
| `Email` / `AdminEmail` | Poprawny adres e-mail | `Email` publikowany na dokumentach; `AdminEmail` odbiera zapytania z `/api/contact` |
| `PhoneNumber` | Format E.164 / PL (`+48 ...`) | Kontakt na umowach, wizytówce i w stopce powiadomień e-mail |
| `RegulationsText` | Tekst wieloliniowy (opcjonalny) | Własny regulamin wypożyczalni akceptowany w koszyku (fallback: `DefaultRentalRegulations`) |

---

## Powiązana dokumentacja

- [**Architektura systemu (`doc/ARCHITECTURE.md`)**](../ARCHITECTURE.md)
- [**Dokumenty prawne i wersjonowanie regulaminów (`doc/setup/LEGAL_DOCUMENTS.md`)**](../setup/LEGAL_DOCUMENTS.md)
- [**Dokumentacja API (`doc/API_DOCUMENTATION.md`)**](../API_DOCUMENTATION.md)

# Dokumentacja HTTP & REST API — SportRental (RentSpot)

Wszystkie endpointy REST API są hostowane wewnątrz zunifikowanego procesu **`SportRental.Admin`** (`.NET 11` Minimal APIs, podzielone domenowo w katalogu `SportRental.Admin/Api/`). Nie istnieje oddzielny serwer `SportRental.Api` ani `MediaStorage`.

---

## Informacje podstawowe

- **Adres bazowy (lokalnie):** `http://localhost:5001`
- **Adres bazowy (produkcja):** `https://<TWOJA_DOMENA_LUB_APP_SERVICE>`
- **Swagger / OpenAPI (tylko `Development`):** `http://localhost:5001/swagger`
- **Format danych:** `application/json; charset=utf-8` (`camelCase`), błędy walidacji i wyjątków zwracane zgodnie ze standardem RFC 9110 **`ProblemDetails`**.
- **Uwierzytelnianie:**
  - **Ciasteczka ASP.NET Core Identity** (dla zalogowanych użytkowników przeglądarkowych — dla ścieżek `/api/*` brak autoryzacji zwraca bezpośrednio `401 Unauthorized` / `403 Forbidden` zamiast przekierowania HTML do `/Account/Login`).
  - **Tokeny Bearer JWT** (`Authorization: Bearer <token>` z `/api/auth/login` lub `/api/auth/register` dla sesji klienckich).
- **Kontekst wypożyczalni (`X-Tenant-Id`):** Endpointy operujące w kontekście pojedynczej wypożyczalni wymagają nagłówka `X-Tenant-Id: <guid>`. Endpointy przekrojowe marketplace'u (`/api/marketplace/*`, `/api/tenants/locations`, `/sitemap.xml`, `/robots.txt`, `/health`) działają międzytenantowo.

---

## Limity zapytań (Rate Limiting)

Middleware `UseRateLimiter` partycjonuje ruch po docelowym adresie IP klienta (z uwzględnieniem zaufanego `X-Forwarded-For` za proxy Azure App Service):

| Polityka | Limit | Zastosowanie |
|---|---|---|
| `api` | `120` żądań / 1 min (kolejka: 10) | Ogólne endpointy katalogowe i operacyjne `/api/*` |
| `auth` | `5` żądań / 1 min (kolejka: 0) | Logowanie, rejestracja i wrażliwe operacje uwierzytelniania (`429 Too Many Requests` przy przekroczeniu) |
| `session` | `30` żądań / 1 min | Odświeżanie sesji i weryfikacja dostępu gościa |
| `ai` | Osobny limit per IP/użytkownik | Czat AI (`/api/ai/*`) oraz sesje głosowe Realtime |

---

## Moduły endpointów (`SportRental.Admin/Api/`)

### 1. Katalog, lokalizacje i opinie (`Endpoints.Catalog.cs`)

| Metoda | Ścieżka | Nagłówek `X-Tenant-Id` | Opis |
|---|---|---|---|
| `GET` | `/api/products` | Wymagany (lub query/agregat) | Lista aktywnych produktów z wyliczoną dostępnością w 2 zapytaniach SQL, stawkami dobowymi/godzinowymi, lokalizacją i wariantami zdjęć. |
| `GET` | `/api/products/{id:guid}` | Wymagany | Szczegóły pojedynczego produktu wraz ze specyfikacją i stanem magazynowym. |
| `GET` | `/api/tenants/locations` | Niewymagany | Lista wypożyczalni z koordynatami GPS (`lat`, `lon`), miastem, województwem, godzinami otwarcia i logo dla widoku `/map`. |
| `GET` | `/api/reviews` | Opcjonalny | Publiczne opinie klientów oraz zagregowane oceny wypożyczalni/sprzętu. |
| `POST` | `/api/reviews` | Wymagany | Dodanie opinii po zakończonym wypożyczeniu (weryfikacja tokenu/klienta). |

### 2. Uwierzytelnianie klienta i profil (`Endpoints.CustomerAuth.cs`)

| Metoda | Ścieżka | Polityka | Opis |
|---|---|---|---|
| `POST` | `/api/auth/register` | `auth` | Rejestracja konta klienta bez ujawniania istnienia adresu e-mail (ochrona przed enumeracją kont). |
| `POST` | `/api/auth/login` | `auth` | Logowanie klienta i wystawienie tokenu JWT / sesji. |
| `POST` | `/api/guest-access` | `auth` | Bezpieczny wgląd w rezerwację gościa na podstawie numeru zamówienia/wypożyczenia i weryfikacji kontaktowej. |
| `GET` | `/api/customers/{id:guid}` | `api` | Pobranie profilu klienta w obrębie bieżącego tenanta. |
| `PUT` | `/api/customers/{id:guid}` | `api` | Aktualizacja danych kontaktowych i adresowych klienta. |

### 3. Blokady koszyka (Holds) i wypożyczenia (`Endpoints.RentalsAndHolds.cs`)

| Metoda | Ścieżka | Opis |
|---|---|---|
| `POST` | `/api/holds` | Utworzenie tymczasowej blokady rezerwacyjnej (`ReservationHold` z TTL) chroniącej dostępność sprzętu w koszyku; odporne na konflikty współbieżności PostgreSQL (`40001`). |
| `POST` | `/api/holds/{id:guid}/refresh` | Przedłużenie ważności aktywnej blokady koszyka (z predykatem `TenantId` wykorzystującym indeksy złożone). |
| `DELETE` | `/api/holds/{id:guid}` | Zwolnienie blokady koszyka. |
| `GET` | `/api/my-rentals` | Historia i aktywne wypożyczenia zalogowanego klienta (bez skorelowanych podzapytań N+1, z informacją o płatnościach, kaucji i możliwości anulowania). |
| `GET` | `/api/my-rentals/{id:guid}` | Szczegóły pojedynczego wypożyczenia klienta wraz z bezpiecznym linkiem do umowy PDF. |
| `POST` | `/api/rentals` | Utworzenie wypożyczenia powiązanego ze zweryfikowaną płatnością. |
| `DELETE` | `/api/rentals/{id:guid}` | Anulowanie wypożyczenia zgodnie z regułami `RentalGuards` i `RentalLifecycleService`. |

### 4. Wycena koszyka, Stripe Checkout i SMS (`Endpoints.CheckoutAndSms.cs`, `ConfirmationEndpoints.cs`)

| Metoda | Ścieżka | Opis |
|---|---|---|
| `POST` | `/api/payments/quote` | Kalkulacja kwoty najmu (z uwzględnieniem reguł cenowych `PricingRule`, kodów rabatowych `DiscountCode` i voucherów) oraz zwrotnej kaucji. |
| `POST` | `/api/checkout/sessions` | Utworzenie wielotenantowej sesji **Stripe Checkout** (`MarketplaceOrder` + `CheckoutSession`); wywołanie Stripe odbywa się poza transakcją DB. |
| `POST` | `/api/stripe/webhook` | Odbiór podpisanych zdarzeń Stripe (`Stripe-Signature` weryfikowany kluczem `Stripe:WebhookSecret`), finalizacja `MarketplaceOrder`, generowanie umów PDF i wysyłka powiadomień. |
| `POST` | `/api/sms/incoming` | Webhook przychodzących odpowiedzi SMS (SMSAPI / SerwerSMS). |
| `GET/POST` | `/confirm/{token}` | Strona potwierdzenia warunków najmu i regulaminu przez klienta z linku SMS/e-mail (w stylistyce RentSpot DS v2, ze znacznikami czasu w `Europe/Warsaw`). |

### 5. Media, prywatne pliki PDF i kody kreskowe (`Endpoints.Media.cs`, `Program.cs`)

| Metoda | Ścieżka | Opis |
|---|---|---|
| `POST` | `/api/products/{id:guid}/image` | Przesłanie zdjęcia produktu (`JPEG`/`PNG`/`WebP`, do 8 MB) i wygenerowanie responsywnych wariantów `w400`, `w800`, `w1280` przez `SkiaSharp` do Azure Blob Storage lub `AppDataFileStorage`. |
| `POST` | `/api/tenants/{id:guid}/logo` | Przesłanie logotypu wypożyczalni (wymaga uprawnień właściciela danego tenanta lub `SuperAdmin`). |
| `GET` | `/files/images/{**path}` | Statyczne serwowanie publicznych zdjęć produktów z nagłówkiem `Cache-Control: public, max-age=604800` (ścieżki `/files/_private/*` oraz `/files/contracts/*` są zablokowane i zwracają `404`). |
| `GET` | `/api/private-files/{token}` | Pobranie prywatnego dokumentu PDF (umowy najmu / faktury) na podstawie krótkotrwałego, podpisanego tokenu `ITimeLimitedDataProtector`. Zwraca `200 application/pdf` z `Cache-Control: private, no-store` lub `403 Forbidden` dla wygasłego/zmodyfikowanego tokenu. |

### 6. Integracje zewnętrzne, AI i SEO (`Endpoints.Integrations.cs`, `AiChatEndpoints.cs`, `Program.cs`)

| Metoda | Ścieżka | Opis |
|---|---|---|
| `GET` | `/api/google-calendar/connect` | Rozpoczęcie przepływu OAuth2 Google Calendar z podpisanym kryptograficznie parametrem `state`. |
| `GET` | `/api/google-calendar/callback` | Obsługa powrotu OAuth2 i zapis zaszyfrowanego `RefreshToken` (`enc:v1:...`). |
| `POST` | `/api/ai/chat` | Konwersacyjny asystent `Ziarno` (`gpt-6.1-sol-eu`) z obsługą narzędzi odczytu i per-tenant trybu zapisu (`AiWriteMode.Suggest` / `AutoExecute`). |
| `GET` | `/robots.txt` | Statyczne reguły indeksacji dla robotów wyszukiwarek (blokujące `/admin/`, `/Account/`, `/api/`, `/files/_private/`) ze wskazaniem mapy witryny. |
| `GET` | `/sitemap.xml` | Dynamiczna mapa XML publicznych stron i aktywnych produktów (z automatycznym wykluczeniem wypożyczalni demonstracyjnych `IsDemo == true`). |
| `GET` | `/health` | Sprawdzenie stanu aplikacji i połączenia z bazą PostgreSQL. |

---

## Format błędów (`ProblemDetails`)

Wszystkie nieobsłużone wyjątki oraz błędy walidacji dla ścieżek `/api/*` zwracają ustrukturyzowany obiekt JSON (nigdy stronę HTML `/Error` ani ślad stosu w środowisku produkcyjnym):

```json
{
  "type": "https://tools.ietf.org/html/rfc9110#section-15.5.1",
  "title": "One or more validation errors occurred.",
  "status": 400,
  "errors": {
    "items": ["Koszyk musi zawierać co najmniej jedną pozycję."]
  },
  "traceId": "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01"
}
```

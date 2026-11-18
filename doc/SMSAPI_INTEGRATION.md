# Integracja SMS (`SMSAPI.pl` / `SerwerSMS`) — SportRental (RentSpot)

Platforma **SportRental** wykorzystuje wielodostawcowy router powiadomień SMS (`SmsSenderRouter` + `DemoAwareSmsSender`) obsługujący [SMSAPI.pl](https://www.smsapi.pl), SerwerSMS oraz tryb konsolowy dla środowiska deweloperskiego.

---

## Zakres funkcjonalny

- **Potwierdzenia rezerwacji (`/confirm/{token}`):** wysyłka unikalnego linku akceptacji warunków najmu i regulaminu.
- **Automatyczne przypomnienia (`RentalReminderService` — timer 5 min):**
  - najmy dobowe: przypomnienie `24h` przed startem,
  - najmy godzinowe: przypomnienie `30 min` przed startem,
  - przypomnienie końcowe `30 min` przed terminem zwrotu sprzętu (równolegle SMS + e-mail).
- **Podziękowania po zwrocie sprzętu** oraz ręczne przypomnienia płatnicze z widoku `/admin/payments`.
- **Raporty doręczeń (`/api/sms/callback`):** odbiór statusów doręczenia z bramki operatorskiej (`GET` i `POST`, odpowiedź `200 OK` z literalnym ciałem `OK`).
- **Twarda izolacja piaskownicy Demo (`Tenant.IsDemo`):** `DemoAwareSmsSender` oraz `RentalReminderService` blokują wysyłkę prawdziwych wiadomości SMS dla wypożyczalni demonstracyjnych, logując zdarzenie wyłącznie diagnostycznie.

---

## Bezpieczna konfiguracja (Azure Key Vault / User Secrets)

> [!IMPORTANT]
> Nigdy nie zapisuj tokenów OAuth SMSAPI w plikach `appsettings*.json`. W produkcji token pochodzi wyłącznie z **Azure Key Vault** (`DefaultAzureCredential`), a lokalnie z `dotnet user-secrets`.

### Klucze konfiguracyjne

| Klucz `IConfiguration` | Nazwa sekretu w Azure Key Vault | Opis |
|---|---|---|
| `Sms:Provider` | `Sms--Provider` | Aktywny dostawca: `SmsApi`, `SerwerSms` lub `Console` (domyślnie bezpieczny log konsolowy). |
| `smsApi:isEnabled` | `smsApi--isEnabled` | Flaga aktywacji wysyłki przez SMSAPI (`true` / `false`). |
| `smsApi:authToken` | `smsApi--authToken` | Token OAuth2 wygenerowany w panelu SMSAPI z uprawnieniem `sms:send`. |
| `smsApi:senderName` | `smsApi--senderName` | Zweryfikowane pole nadawcy (max 11 znaków alfanumerycznych) lub `Test` dla konta testowego. |
| `smsApi:sendConfirmationAttempts` | `smsApi--sendConfirmationAttempts` | Liczba ponowień przy przejściowym błędzie HTTP (domyślnie `5`). |

```bash
# Przykład zapisu tokenu w Azure Key Vault
az keyvault secret set --vault-name "<KEY_VAULT_NAME>" --name "Sms--Provider" --value "SmsApi"
az keyvault secret set --vault-name "<KEY_VAULT_NAME>" --name "smsApi--isEnabled" --value "true"
az keyvault secret set --vault-name "<KEY_VAULT_NAME>" --name "smsApi--authToken" --value "<SMSAPI_OAUTH_TOKEN>"
az keyvault secret set --vault-name "<KEY_VAULT_NAME>" --name "smsApi--senderName" --value "Test"
```

---

## Architektura modułu (`SportRental.Admin/Services/Sms/`)

- `ISmsSender` — kontrakt wysyłki wiadomości transakcyjnych, potwierdzeń i przypomnień.
- `SmsSenderRouter` — wybór docelowego adaptera na podstawie `Sms:Provider`.
- `DemoAwareSmsSender` — dekorator żądaniowy blokujący realne wyjście SMS dla `Tenant.IsDemo == true`.
- `SmsApiSender` — integracja z oficjalnym SDK `SMSAPI.pl 2.2.1` (normalizacja polskich numerów telefonów `+48` → `9` cyfr, retry na błędach przejściowych).
- `SmsApiCallbackEndpoints` (`/api/sms/callback`, `/api/sms/incoming`) — obsługa raportów doręczeń (`DELIVERED`, `UNDELIVERED`, `EXPIRED`, `SENT`, `REJECTED`) oraz odpowiedzi przychodzących.

---

## Konfiguracja Callback URL w panelu SMSAPI.pl

1. W panelu **SMSAPI.pl → Ustawienia → Adresy URL callback** ustaw adres raportów doręczeń:
   ```text
   https://<TWOJA_DOMENA>/api/sms/callback
   ```
2. Endpoint obsługuje zarówno weryfikacyjne żądanie `GET`, jak i produkcyjne powiadomienia `POST`, zwracając wymagany przez SMSAPI kod `200` i tekst `OK`.

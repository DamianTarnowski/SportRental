# Przypięcie własnej domeny (Custom Domain + TLS + integracje zewnętrzne)

Przewodnik krok po kroku do podłączenia własnej domeny produkcyjnej (np. `example.pl` oraz `www.example.pl`) do zunifikowanego wdrożenia **RentSpot / SportRental** na **Azure App Service (Linux)** bez przestoju sesji, płatności Stripe, powiadomień SMS/e-mail ani logowania OAuth.

> **Bezpieczeństwo repozytorium publicznego:** wszystkie nazwy zasobów poniżej są symboliczne (`<RESOURCE_GROUP>`, `<APP_SERVICE_NAME>`, `<KEY_VAULT_NAME>`, `<TWOJA_DOMENA>`, `<INBOUND_IP>`, `<ASUID_TOKEN>`). Rzeczywiste wartości odczytaj z Azure CLI i nigdy nie zapisuj ich w repozytorium.

---

## 1. Odczyt parametrów weryfikacyjnych z Azure App Service

Pobierz adres IP wejściowy (`inboundIpAddress`) oraz identyfikator weryfikacji domeny (`customDomainVerificationId`):

```bash
az webapp show \
  --resource-group <RESOURCE_GROUP> \
  --name <APP_SERVICE_NAME> \
  --query "{inboundIp:inboundIpAddress, asuid:customDomainVerificationId, defaultHost:defaultHostName, alwaysOn:siteConfig.alwaysOn}" \
  --output json
```

Upewnij się również, że `AlwaysOn` oraz `HTTPS Only` są włączone (wymagane dla całodobowej pracy przypomnień SMS/e-mail i ciasteczek `__Host-`):

```bash
az webapp config set --resource-group <RESOURCE_GROUP> --name <APP_SERVICE_NAME> --always-on true
az webapp update --resource-group <RESOURCE_GROUP> --name <APP_SERVICE_NAME> --https-only true
```

---

## 2. Konfiguracja rekordów DNS u rejestratora domeny

Skonfiguruj zarówno domenę główną (**apex**, `@`), jak i subdomenę `www`:

| Typ | Nazwa / Host | Wartość | TTL | Przeznaczenie |
|---|---|---|---|---|
| `TXT` | `asuid` | `<ASUID_TOKEN>` | `300` | Weryfikacja własności domeny głównej w Azure |
| `A` | `@` | `<INBOUND_IP>` | `300` | Kierowanie domeny głównej (`<TWOJA_DOMENA>`) na App Service |
| `TXT` | `asuid.www` | `<ASUID_TOKEN>` | `300` | Weryfikacja własności subdomeny `www` w Azure |
| `CNAME` | `www` | `<APP_SERVICE_NAME>.azurewebsites.net` | `300` | Kierowanie `www.<TWOJA_DOMENA>` na App Service |

*(Opcjonalnie dla poczty transakcyjnej we własnej domenie skonfiguruj rekordy `SPF`, `DKIM` oraz `DMARC` zgodnie z wymaganiami dostawcy SMTP).*

Sprawdź propagację DNS przed kolejnym krokiem:

```bash
nslookup -type=TXT asuid.<TWOJA_DOMENA>
nslookup <TWOJA_DOMENA>
nslookup www.<TWOJA_DOMENA>
```

---

## 3. Dodanie domen i bezpłatnych certyfikatów Managed TLS w Azure

> **Uwaga:** App Service Managed Certificates wymagają weryfikacji HTTP na ścieżce `/.well-known/*`. Middleware przekierowań kanonicznych w aplikacji (`App:CanonicalHost`) automatycznie przepuszcza `/.well-known/*`, jednak najprościej włączyć `App:CanonicalHost` dopiero po wystawieniu certyfikatów (krok 6).

```bash
# 1) Podpięcie obu nazw hostów do App Service
az webapp config hostname add \
  --resource-group <RESOURCE_GROUP> \
  --webapp-name <APP_SERVICE_NAME> \
  --hostname <TWOJA_DOMENA>

az webapp config hostname add \
  --resource-group <RESOURCE_GROUP> \
  --webapp-name <APP_SERVICE_NAME> \
  --hostname www.<TWOJA_DOMENA>

# 2) Wygenerowanie zarządzanych certyfikatów TLS (automatyczne odnawianie przez Azure)
az webapp config ssl create \
  --resource-group <RESOURCE_GROUP> \
  --name <APP_SERVICE_NAME> \
  --hostname <TWOJA_DOMENA>

az webapp config ssl create \
  --resource-group <RESOURCE_GROUP> \
  --name <APP_SERVICE_NAME> \
  --hostname www.<TWOJA_DOMENA>

# 3) Powiązanie certyfikatów SNI SSL (pobierz thumbprint z `az webapp config ssl list`)
az webapp config ssl bind \
  --resource-group <RESOURCE_GROUP> \
  --name <APP_SERVICE_NAME> \
  --certificate-thumbprint <THUMBPRINT_APEX> \
  --ssl-type SNI

az webapp config ssl bind \
  --resource-group <RESOURCE_GROUP> \
  --name <APP_SERVICE_NAME> \
  --certificate-thumbprint <THUMBPRINT_WWW> \
  --ssl-type SNI
```

---

## 4. Konfiguracja adresów URL w aplikacji (faza przejściowa wielodomenowa)

Aplikacja używa zunifikowanego resolvera (`ClientAppUrlResolver`) dla wszystkich linków bezpieczeństwa:
- przekierowań płatności Stripe (`/checkout/success`, `/checkout/cancel`),
- linków potwierdzenia wynajmu SMS i e-mail (`/confirm/{token}`),
- potwierdzeń rejestracji konta (`/Account/ConfirmEmail`) i odzyskiwania zamówienia gościa (`/guest-access`),
- ankiet opinii po zwrocie (`/ankieta/{id}`, `/reviews/opt-out`),
- dynamicznych plików SEO (`/robots.txt` z pełnym adresem `Sitemap:`, `/sitemap.xml`, `<link rel="canonical">` oraz `og:url`).

W fazie przejściowej (gdy równolegle działa domena docelowa i dotychczasowy host `*.azurewebsites.net`) ustaw:

```bash
az webapp config appsettings set \
  --resource-group <RESOURCE_GROUP> \
  --name <APP_SERVICE_NAME> \
  --settings \
    App__PublicBaseUrl="https://<TWOJA_DOMENA>" \
    App__AllowedPublicHosts="<TWOJA_DOMENA>,www.<TWOJA_DOMENA>,<APP_SERVICE_NAME>.azurewebsites.net"
```

Dzięki `App:AllowedPublicHosts`:
- użytkownik rozpoczynający płatność na dowolnej z zaufanych domen wraca dokładnie na tę samą domenę, na której przeglądarka przechowuje ciasteczko `__Host-sr_access_token` (brak utraty sesji po powrocie ze Stripe),
- podrobione nagłówki `Host` spoza białej listy są odrzucane (ochrona przed *Host Header Injection*).

---

## 5. Aktualizacja zewnętrznych integracji przed włączeniem przekierowania `301`

1. **Stripe (Dashboard → Developers → Webhooks):**
   - Zaktualizuj adres endpointu webhooka na `https://<TWOJA_DOMENA>/api/payments/webhook` (lub dodaj drugi endpoint z jego własnym `Signing secret` zapisanym w Key Vault jako `Stripe--WebhookSecret`).
   - Zdarzenia wymagane na endpoincie:
     - `checkout.session.completed`
     - `checkout.session.async_payment_succeeded` *(rozliczenia asynchroniczne Przelewy24)*
     - `checkout.session.async_payment_failed`
   - Przy przejściu z trybu testowego na produkcyjny podmień w Key Vault (`<KEY_VAULT_NAME>`) sekrety `Stripe--SecretKey`, `Stripe--PublishableKey` oraz `Stripe--WebhookSecret` i upewnij się w panelu Stripe (*Settings → Payment methods*), że dla waluty `PLN` aktywne są metody **Cards**, **BLIK** oraz **Przelewy24** (aplikacja posiada też automatyczny fallback do samej karty, gdyby BLIK/P24 oczekiwały na weryfikację operatora).
2. **SMSAPI.pl (Ustawienia → Adresy raportów CALLBACK — opcjonalnie):**
   - Adres raportów doręczeń: `https://<TWOJA_DOMENA>/api/sms/callback` (obsługuje `GET` i `POST`, zwraca wymagane `OK`).
   - Pole nadawcy (`smsApi:senderName`): domyślnie `2WAY` lub zatwierdzona nazwa własna marki w panelu SMSAPI (max 11 znaków).
3. **Google OAuth (Google Cloud Console → Credentials — jeśli włączone logowanie Google / synchronizacja Google Calendar):**
   - Dodaj do *Authorized redirect URIs*:
     - `https://<TWOJA_DOMENA>/signin-google`
     - `https://<TWOJA_DOMENA>/api/google-calendar/callback`

---

## 6. Włączenie kanonicznego przekierowania `301` (`App:CanonicalHost`)

Po potwierdzeniu certyfikatów TLS i webhooków włącz stałe przekierowanie `301 Moved Permanently` ze wszystkich domen pomocniczych (`www.<TWOJA_DOMENA>` oraz `<APP_SERVICE_NAME>.azurewebsites.net`) na jedną domenę kanoniczną:

```bash
az webapp config appsettings set \
  --resource-group <RESOURCE_GROUP> \
  --name <APP_SERVICE_NAME> \
  --settings \
    App__CanonicalHost="<TWOJA_DOMENA>" \
    App__PublicBaseUrl="https://<TWOJA_DOMENA>" \
    App__AllowedPublicHosts="<TWOJA_DOMENA>"
```

Middleware `App:CanonicalHost` przekierowuje żądania `GET`/`HEAD` kodem `301` na `https://<TWOJA_DOMENA>`, automatycznie zwalniając z przekierowania sondy zdrowia (`/health`, `/health/ready`), webhooki płatności (`/api/payments/webhook`), raporty SMS (`/api/sms/*`) oraz ścieżki odnawiania certyfikatów TLS (`/.well-known/*`).

---

## 7. Checklista weryfikacji po przepięciu domeny

```bash
# 1) Przekierowanie kanoniczne 301 z www i domyślnego hosta Azure
curl -I https://www.<TWOJA_DOMENA>/home
# Oczekiwane: HTTP/2 301, Location: https://<TWOJA_DOMENA>/home

# 2) Zdrowie aplikacji i bazy danych
curl -fsS https://<TWOJA_DOMENA>/health

# 3) SEO — bezwzględny adres Sitemap oraz tag canonical
curl -fsS https://<TWOJA_DOMENA>/robots.txt | grep "Sitemap: https://<TWOJA_DOMENA>/sitemap.xml"
curl -fsS https://<TWOJA_DOMENA>/home | grep 'rel="canonical" href="https://<TWOJA_DOMENA>/home"'

# 4) Callback SMSAPI
curl -fsS "https://<TWOJA_DOMENA>/api/sms/callback"
# Oczekiwane: OK
```

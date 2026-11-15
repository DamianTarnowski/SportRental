# 🧪 Stripe Sandbox — Przewodnik testowania płatności

## 🚀 Quick Start (zunifikowany host `SportRental.Admin`)

Cała platforma (Marketplace `InteractiveAuto` + Panel Partnera + REST API `/api/*`) działa w jednym procesie `SportRental.Admin` pod adresem `http://localhost:5001`.

### 1. Skonfiguruj klucze testowe Stripe (`dotnet user-secrets` lub Azure Key Vault)

Nigdy nie umieszczaj kluczy w plikach commitowanych do repozytorium:

```powershell
cd SportRental.Admin
dotnet user-secrets set "Stripe:SecretKey" "sk_test_<TWOJ_KLUCZ_TESTOWY>"
dotnet user-secrets set "Stripe:PublishableKey" "pk_test_<TWOJ_KLUCZ_PUBLICZNY>"
```

### 2. Uruchom aplikację i przekierowanie webhooków

```powershell
# Terminal 1: zunifikowany host Blazor Web App + API
dotnet run --project SportRental.Admin --urls "http://localhost:5001"

# Terminal 2: przekierowanie podpisanych webhooków Stripe CLI
stripe listen --forward-to http://localhost:5001/api/payments/webhook
```

Skopiuj wyświetlony przez `stripe listen` sekret podpisu (`whsec_...`), zapisz go w `user-secrets` i zrestartuj `SportRental.Admin`:

```powershell
dotnet user-secrets set "Stripe:WebhookSecret" "whsec_<SEKRET_ZE_STRIPE_CLI>" --project SportRental.Admin
```

> [!IMPORTANT]
> Endpoint `POST /api/payments/webhook` **zawsze** wymaga poprawnego podpisu `Stripe-Signature` oraz skonfigurowanego `Stripe:WebhookSecret` (zarówno w `Development`, jak i na produkcji). Puste lub brakujące ustawienie zwraca błąd weryfikacji podpisu.

### 3. Przetestuj pełny przepływ płatności

1. Otwórz `http://localhost:5001/products`
2. Dodaj sprzęt do koszyka i przejdź do `/checkout`
3. Zostaniesz przekierowany do hostowanej sesji **Stripe Checkout**
4. Użyj karty testowej: **`4242 4242 4242 4242`**, dowolna przyszła data ważności (np. `12/34`) i dowolny 3-cyfrowy kod CVC
5. Po zatwierdzeniu płatności nastąpi powrót na `/checkout/success`, a `CheckoutFinalizationService` / webhook `checkout.session.completed` sfinalizuje `MarketplaceOrder` oraz powiązane rekordy `Rental`, wygeneruje prywatną umowę PDF i wyśle powiadomienia.

---

## 💳 Karty testowe Stripe (Sandbox)

| Scenariusz | Numer karty / kod | Oczekiwany wynik |
|---|---|---|
| Płatność poprawna | `4242 4242 4242 4242` | Sukces (`paid`) |
| Odrzucenie ogólne | `4000 0000 0000 0002` | `Card declined` |
| Brak środków | `4000 0000 0000 9995` | `Insufficient funds` |
| Wymagane 3D Secure (SCA) | `4000 0025 0000 3155` | Dodatkowa autoryzacja 3DS |
| Kod testowy BLIK | `777777` | Sukces |

---

## 🌐 Przepływ Stripe Checkout Session

```mermaid
sequenceDiagram
    User->>+Frontend: Wybiera sprzęt i przechodzi do /checkout
    Frontend->>+API: POST /api/checkout/create-session
    Note over API,Stripe: Wywołanie HTTP do Stripe odbywa się poza transakcją Serializable DB
    API->>+Stripe: Utwórz Checkout Session (metadane: order_id, tenant_ids)
    Stripe-->>-API: Session ID + URL
    API-->>-Frontend: { sessionId, checkoutUrl }
    Frontend->>User: Przekierowanie do checkout.stripe.com
    User->>+Stripe: Autoryzuje płatność
    Stripe->>+API: POST /api/payments/webhook (Stripe-Signature)
    API->>API: Idempotentna finalizacja MarketplaceOrder + Rental + PDF
    Stripe-->>-User: Powrót na /checkout/success
```

---

## 🔧 Przydatne polecenia diagnostyczne Stripe CLI

```powershell
# Symulacja zdarzeń testowych
stripe trigger checkout.session.completed
stripe trigger payment_intent.payment_failed

# Podgląd ostatnich sesji i płatności w trybie testowym
stripe checkout sessions list --limit 10
stripe payment_intents list --limit 10
stripe events list --limit 10
```

## 📚 Dokumentacja zewnętrzna

- **Stripe Checkout:** https://docs.stripe.com/payments/checkout
- **Stripe Webhooks:** https://docs.stripe.com/webhooks
- **Karty testowe:** https://docs.stripe.com/testing
- **Stripe CLI:** https://docs.stripe.com/stripe-cli

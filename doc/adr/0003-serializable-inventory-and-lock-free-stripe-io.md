# ADR-0003: PostgreSQL `Serializable` Inventory Locking (`40001` Retry) Decoupled from External Stripe HTTP I/O

- **Status:** Accepted (2026)
- **Context:** Equipment rentals span arbitrary date/hour intervals (`[StartDateUtc, EndDateUtc)`), where multiple customers can contend for the last available units while paying deposits via synchronous (`card`, `BLIK`) or asynchronous (`Przelewy24`) Stripe Checkout flows.

## Problem

1. Under PostgreSQL's default `Read Committed` isolation, two concurrent requests checking overlapping rental intervals both observe `available >= 1` and commit (*write skew*), causing physical equipment overbooking.
2. Conversely, wrapping external HTTP calls (`Stripe.Checkout.SessionService.CreateAsync` or `RefundService.CreateAsync`) *inside* a `Serializable` transaction or `SELECT ... FOR UPDATE` lock stalls database connections during network latency spikes and risks double-charging on `40001` transaction retries.

## Decision

1. **`PostgresSerializationRetry` (`IsolationLevel.Serializable`):** Short, pure-SQL critical sections (`POST /api/holds`, `POST /api/rentals`, `CheckoutFinalizationService`, `DiscountService.RedeemAsync`, `VoucherService.RedeemAsync`) execute inside `Serializable` transactions on fresh `ApplicationDbContext` instances, automatically retrying transient `40001` (`serialization_failure`) and `40P01` (`deadlock_detected`) SQLSTATEs with exponential backoff and `5–25 ms` random jitter.
2. **Strict Separation of External Stripe I/O:**
   - `POST /api/checkout/create-session` validates active `ReservationHold` records, persists `CheckoutSession` with a unique `IdempotencyKey`, and invokes Stripe Checkout **outside any open database transaction** (falling back from `["card", "blik", "p24"]` to `["card"]` under a `:card` idempotency suffix if local methods are inactive).
   - `RentalLifecycleService` and `CheckoutFinalizationService` execute Stripe refunds **after** releasing database locks.
3. **Version-Agnostic Webhook Verification:** `POST /api/payments/webhook` validates `Stripe-Signature` via `Stripe.EventUtility.ValidateSignature` and parses event envelopes via `System.Text.Json`, cleanly handling newer Stripe account API versions (e.g. `2025-09-30.clover`) as well as deferred `Przelewy24` settlements (`payment_status = "unpaid"` on `checkout.session.completed` followed by `checkout.session.async_payment_succeeded`).

## Consequences & Trade-Offs

- **Positive:** Mathematically prevents overbooking and voucher double-spend under parallel load while keeping Npgsql transactions sub-10ms and connection pools healthy during external gateway slowdowns.
- **Trade-Off:** If a customer completes an async bank transfer after a 35-minute hold has expired and another customer took the last item, `CheckoutFinalizationService` detects the conflict inside `Serializable` and triggers an automatic Stripe refund rather than overbooking.
- **Verification:** `Etap1HardeningPostgresTests.cs` (`FOR UPDATE NOWAIT` probe proving zero row locks during Stripe refund I/O), `Etap15ConcurrencyAndTenancyPostgresTests.cs`, and `WebhookAndCustomDomainReadinessTests.cs`.

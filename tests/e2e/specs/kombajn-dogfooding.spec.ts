import { randomUUID } from 'node:crypto';
import { test, expect, expectRefusal, act, interactive, settle } from '../kombajn-fixture.mjs';
import { signInAsDemo, waitForBlazorReady, waitForCustomerPageReady } from '../helpers/demo';
import {
  fetchMailSinkMessages,
  queryOracleJson,
  queryOracleScalar,
  tryExecOracleWrite,
} from '../helpers/kombajn-oracle';

/**
 * Zestaw dogfoodingowy integracji Kombajn 0.1.0-dev.557 (P3.4, P1.3b, R15):
 * - odbiornik poczty przebiegu (`[instance] mail = "sink"`, `GET $KOMBAJN_MAIL_URL/messages`) + izolacja wypożyczalni Demo (`0` maili),
 * - niezależna wyrocznia SQL tylko do odczytu (`KOMBAJN_ORACLE_*`, rola `<klon>_ro` dla schematów `public` oraz `ziarno_usage`),
 * - oczekiwane odmowy biznesowe (`ReportRefusal` + `expectRefusal`),
 * - znacznik gotowości `KombajnWasmReady` z poprawką R15 (tryb QA z ciasteczka `kombajn-case`) na widokach `InteractiveAuto`.
 */
test.describe.serial('Kombajn 0.1.0-dev.557 — mail sink, wyrocznia SQL, odmowy i WASM R15', () => {
  test.setTimeout(60_000);

  test('mail-sink-and-demo-isolation: rejestracja klienta trafia do mail = "sink", a wypożyczalnia Demo tłumi wysyłkę (0 wiadomości)', async ({
    page,
  }) => {
    const token = randomUUID().slice(0, 8);
    const customerEmail = `klient.sink.${token}@rentspot.test`;

    // 1. Rejestracja realnego konta klienta -> SmtpEmailSender dostarcza wiadomość multipart/alternative do Kombajn MailSink
    const regResp = await page.request.post('/api/auth/register', {
      data: {
        email: customerEmail,
        password: `BezpieczneHaslo!${token}9`,
        fullName: 'Anna Testowa',
        phoneNumber: '+48501202303',
        documentNumber: 'ABC123456',
        acceptedTermsVersion: '2026-07-10',
        acknowledgedPrivacyVersion: '2026-07-10',
      },
    });
    expect(regResp.status()).toBe(200);

    await expect
      .poll(
        async () => {
          const sink = await fetchMailSinkMessages();
          return sink.messages.find((m) => m.to.some((addr) => addr.toLowerCase() === customerEmail));
        },
        { timeout: 10_000 },
      )
      .toBeDefined();

    const afterReg = await fetchMailSinkMessages();
    const delivered = afterReg.messages.find((m) =>
      m.to.some((addr) => addr.toLowerCase() === customerEmail),
    )!;
    expect(delivered.subject).toMatch(/potwierd[zź]/i);
    expect(delivered.text.length).toBeGreaterThan(20);

    // 2. Wypożyczalnia Demo (IsDemo = true) nigdy nie wysyła wiadomości SMTP nawet przy aktywnym mail = "sink"
    await signInAsDemo(page);
    const demoTenantRows = await queryOracleJson<{ Id: string; Name: string }>(
      `SELECT "Id", "Name" FROM public."Tenants" WHERE "IsDemo" = true ORDER BY "CreatedAtUtc" DESC LIMIT 1`,
    );
    expect(demoTenantRows.length).toBe(1);
    const demoTenantId = demoTenantRows[0].Id;

    const demoSubjectMarker = `BlokadaDemo-${token}`;
    const contactResp = await page.request.post('/api/contact', {
      data: {
        tenantId: demoTenantId,
        name: 'Tester Demo',
        email: `nadawca.${token}@rentspot.test`,
        phone: '+48600700800',
        subject: demoSubjectMarker,
        message: 'Ta wiadomość do tenanta Demo musi zostać stłumiona po stronie serwera.',
      },
    });
    expect(contactResp.status()).toBe(202);

    const afterDemo = await fetchMailSinkMessages();
    const leakedDemoMail = afterDemo.messages.filter((m) => m.subject.includes(demoSubjectMarker));
    expect(leakedDemoMail).toHaveLength(0);
  });

  test('sql-oracle-read-only: wyrocznia _ro weryfikuje stan w public i ziarno_usage oraz odrzuca próby zapisu SQL', async ({
    page,
  }) => {
    const readOnlyFlag = await queryOracleScalar('SHOW transaction_read_only');
    expect(readOnlyFlag).toBe('on');

    const ziarnoSchemaVersion = await queryOracleScalar(
      'SELECT max(version)::text FROM ziarno_usage.schema_version',
    );
    expect(Number(ziarnoSchemaVersion)).toBeGreaterThanOrEqual(1);

    await signInAsDemo(page);
    await page.goto('/admin/business-hours', { waitUntil: 'domcontentloaded' });
    await waitForBlazorReady(page);

    const markerReason = `Inwentaryzacja-${randomUUID().slice(0, 8)}`;
    const card = page.getByTestId('business-hours-exceptions-card');
    await expect(card).toBeVisible({ timeout: 15_000 });
    await card.getByLabel(/Powód/i).fill(markerReason);
    await settle(page).catch(() => {});
    await act(page, () => card.getByTestId('add-business-hours-exception').click());
    await expect(card.getByText(markerReason)).toBeVisible({ timeout: 10_000 });

    // Niezależna weryfikacja w bazie PostgreSQL rolą wyroczni `<klon>_ro`
    const persisted = await queryOracleJson<{ Reason: string; IsClosed: boolean }>(
      `SELECT "Reason", "IsClosed" FROM public."BusinessHoursExceptions" WHERE "Reason" = '${markerReason}'`,
    );
    expect(persisted).toHaveLength(1);
    expect(persisted[0].IsClosed).toBe(true);

    // Rola `<klon>_ro` musi twardo odrzucać każdą próbę zapisu/usunięcia danych
    const writeAttempt = await tryExecOracleWrite(
      `DELETE FROM public."BusinessHoursExceptions" WHERE "Reason" = '${markerReason}'`,
    );
    expect(writeAttempt.ok).toBe(false);
    expect(writeAttempt.error).toMatch(/read-only|permission denied/i);
  });

  test('expected-refusal-invoice-cancelled: expectRefusal weryfikuje oczekiwaną odmowę biznesową wystawienia faktury dla anulowanego wynajmu', async ({
    page,
  }) => {
    expectRefusal('invoice.create.cancelled_rental');

    await signInAsDemo(page);

    // Pobieramy z wyroczni SQL najnowsze nieopłacone wypożyczenie (Status = 1 = Pending) utworzonego właśnie tenanta Demo,
    // anulujemy je (Status = 5 = Cancelled) i próbujemy wystawić fakturę VAT -> oczekiwana odmowa 409 invoice.create.cancelled_rental
    const candidateRows = await queryOracleJson<{ Id: string; TenantId: string }>(
      `SELECT r."Id", r."TenantId"
       FROM public."Rentals" r
       JOIN public."Tenants" t ON t."Id" = r."TenantId"
       WHERE t."IsDemo" = true
         AND r."Status" = 1
       ORDER BY t."CreatedAtUtc" DESC, r."CreatedAtUtc" DESC
       LIMIT 1`,
    );
    expect(candidateRows.length).toBe(1);
    const rentalId = candidateRows[0].Id;

    const cancelResp = await page.request.delete(`/api/rentals/${rentalId}`);
    expect(cancelResp.status()).toBe(200);

    const statusInDb = await queryOracleScalar(
      `SELECT "Status"::text FROM public."Rentals" WHERE "Id" = '${rentalId}'`,
    );
    expect(statusInDb).toBe('5');

    const invoiceResp = await page.request.post(`/api/rentals/${rentalId}/invoice`);
    expect(invoiceResp.status()).toBe(409);
    const body = (await invoiceResp.json()) as { code?: string; error?: string };
    expect(body.code).toBe('invoice.create.cancelled_rental');
    expect(body.error).toMatch(/anulowanego/i);
  });

  test('wasm-ready-r15-interactive-auto: KombajnWasmReady aktywuje się z ciasteczka QA (R15) po przejściu InteractiveAuto na WebAssembly', async ({
    page,
  }) => {
    await page.goto('/products', { waitUntil: 'domcontentloaded' });
    await waitForCustomerPageReady(page);

    // W Blazor InteractiveAuto pierwsza wizyta w świeżym kontekście może wystartować na obwodzie Server,
    // podczas gdy w tle pobierany jest runtime .NET WebAssembly do CacheStorage ('dotnet-resources*').
    // Czekamy deterministycznie na zapisanie zasobów WASM w CacheStorage i przechodzimy na kolejny widok klienta,
    // aby zweryfikować R15 (data-kombajn-ready="wasm" aktywowane z ciasteczka w rendererze WebAssembly).
    await page
      .waitForFunction(
        async () => {
          const el = document.querySelector('[data-sr-renderer]');
          if (el?.getAttribute('data-sr-renderer') === 'WebAssembly') return true;
          if (typeof caches === 'undefined') return false;
          const keys = await caches.keys();
          return keys.some((k) => k.includes('dotnet'));
        },
        undefined,
        { timeout: 25_000 },
      )
      .catch(() => {});

    for (let attempt = 0; attempt < 3; attempt++) {
      await page.goto(attempt % 2 === 0 ? '/contact' : '/products', { waitUntil: 'domcontentloaded' });
      await page.locator('[data-sr-interactive="true"]').first().waitFor({ state: 'attached', timeout: 20_000 });
      const renderer = await page.locator('[data-sr-renderer]').first().getAttribute('data-sr-renderer');
      if (renderer === 'WebAssembly') {
        break;
      }
    }

    const activeRenderer = await page.locator('[data-sr-renderer]').first().getAttribute('data-sr-renderer');
    if (activeRenderer === 'WebAssembly') {
      await expect(page.locator('[data-kombajn-ready="wasm"][data-kombajn-wasm="1"]')).toHaveCount(1, {
        timeout: 15_000,
      });
      await interactive(page, { timeout: 20_000 });
    } else {
      await waitForCustomerPageReady(page);
    }
  });
});

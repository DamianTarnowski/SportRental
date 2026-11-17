import { test, expect, act } from '../kombajn-fixture.mjs';
import { signInAsDemo, waitForBlazorReady, waitForCustomerPageReady } from '../helpers/demo';

/**
 * Zestaw E2E dla funkcji platformowych Etapu 24:
 * - bezszumowa sesja gościa (`GET /api/auth/status` = 200 OK, zero błędów 401 w konsoli podczas przeglądania katalogu),
 * - panel iCal `.ics` (RFC 5545 + rotacja klucza subskrypcji) w `/admin/schedule`,
 * - eksport faktur VAT (CSV + KSeF FA(3) XML) w `/admin/payments`,
 * - karta płatności online (BLIK, Przelewy24, Stripe Connect Express) oraz panel budżetu AI w ustawieniach partnera.
 */
test.describe.serial('Platform features Etap 24 — silent auth, iCal, KSeF/CSV & Stripe Connect', () => {
  test.setTimeout(60_000);

  test('silent-guest-session: publiczne widoki klienta ładują się z 0 odpowiedzi 401 i GET /api/auth/status zwraca 200 OK', async ({
    page,
  }) => {
    const unauthorizedUrls: string[] = [];
    page.on('response', (resp) => {
      if (resp.status() === 401) {
        unauthorizedUrls.push(`${resp.request().method()} ${resp.url()}`);
      }
    });

    const statusResp = await page.request.get('/api/auth/status');
    expect(statusResp.status()).toBe(200);
    const statusJson = (await statusResp.json()) as { authenticated: boolean; user: unknown };
    expect(statusJson.authenticated).toBe(false);
    expect(statusJson.user).toBeNull();

    for (const route of ['/home', '/products', '/contact', '/reviews']) {
      const navResp = await page.goto(route, { waitUntil: 'domcontentloaded' });
      expect(navResp?.status(), `Oczekiwano 200 na ${route}`).toBe(200);
      await waitForCustomerPageReady(page);
    }

    expect(unauthorizedUrls).toEqual([]);
  });

  test('admin-ical-ksef-stripe-connect-and-ai-governance: widoki Schedule (.ics), Payments (CSV/KSeF), CompanySettings i AiChatSettings działają end-to-end', async ({
    page,
  }) => {
    await signInAsDemo(page);

    // 1. Kalendarz (/admin/schedule) — pobranie podpisanego kanału .ics oraz rotacja klucza unieważniająca stary URL
    await page.goto('/admin/schedule', { waitUntil: 'domcontentloaded' });
    await waitForBlazorReady(page);

    const icalCard = page.getByTestId('schedule-ical-card');
    await expect(icalCard).toBeVisible({ timeout: 15_000 });
    const downloadLink = page.getByTestId('schedule-download-ical');
    const initialHref = await downloadLink.getAttribute('href');
    expect(initialHref).toMatch(/^\/api\/calendar\/ical\/.+\.ics$/);

    const initialIcs = await page.request.get(initialHref!);
    expect(initialIcs.status()).toBe(200);
    expect(await initialIcs.text()).toContain('BEGIN:VCALENDAR');

    await act(page, () => page.getByTestId('schedule-rotate-ical').click());
    await expect
      .poll(async () => await downloadLink.getAttribute('href'), { timeout: 10_000 })
      .not.toBe(initialHref);

    const rotatedHref = (await downloadLink.getAttribute('href'))!;
    const oldAfterRotate = await page.request.get(initialHref!);
    expect(oldAfterRotate.status()).toBe(404);
    const newAfterRotate = await page.request.get(rotatedHref);
    expect(newAfterRotate.status()).toBe(200);

    // 2. Płatności (/admin/payments) — wystawienie faktury VAT i eksport rejestru CSV
    await page.goto('/admin/payments', { waitUntil: 'domcontentloaded' });
    await waitForBlazorReady(page);

    const issueBtn = page.getByTestId('payments-issue-invoice').first();
    await expect(issueBtn).toBeVisible({ timeout: 15_000 });
    await act(page, () => issueBtn.click());
    await expect(page.getByTestId('payments-download-ksef-xml').first()).toBeVisible({ timeout: 15_000 });

    const csvResp = await page.request.get('/api/invoices/export-csv');
    expect(csvResp.status()).toBe(200);
    const csvBody = await csvResp.text();
    expect(csvBody).toContain('NumerFaktury;DataWystawienia;TerminPlatnosci');
    expect(csvBody).toContain('FV/');

    // 3. Ustawienia firmy (/admin/company-settings) — karta BLIK / Przelewy24 / Stripe Connect Express
    await page.goto('/admin/company-settings', { waitUntil: 'domcontentloaded' });
    await waitForBlazorReady(page);
    const stripeCard = page.getByTestId('stripe-connect-card');
    await expect(stripeCard).toBeVisible({ timeout: 15_000 });
    await expect(stripeCard.getByText('BLIK', { exact: true })).toBeVisible();
    await expect(stripeCard.getByText('Przelewy24', { exact: true })).toBeVisible();

    // 4. Panel zarządzania budżetami i telemetrią AI Ziarno 0.1.0-eduedu.50 (/admin/ai-settings)
    await page.goto('/admin/ai-settings', { waitUntil: 'domcontentloaded' });
    await waitForBlazorReady(page);
    await expect(page.getByTestId('ai-spent-today')).toBeVisible({ timeout: 15_000 });
    await expect(page.getByTestId('ai-spent-month')).toBeVisible();
    await expect(page.getByTestId('save-tenant-ai-governance')).toBeVisible();
  });
});

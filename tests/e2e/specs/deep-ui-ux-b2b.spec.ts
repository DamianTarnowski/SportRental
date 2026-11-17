import AxeBuilder from '@axe-core/playwright';
import { test, expect, act, settle } from '../kombajn-fixture.mjs';
import {
  e2eShotPath,
  setDarkMode,
  signInAsDemo,
  waitForBlazorReady,
  waitForCustomerPageReady,
} from '../helpers/demo';

/**
 * Zestaw E2E dla Etapów 27–33 (MudBlazor 9.14 + ekosystem rozszerzeń, głębokie UX/UI, B2B NIP/KSeF FA(3) i Dark Mode WCAG 2.1 AA):
 * - interaktywny planer `Heron.MudCalendar` (`Planer`) w `/admin/schedule`, wielokrotny filtr `MudComboBox`
 *   oraz deep-linki skanera kodów w `/admin/products?tab=service` i `/admin/equipment-handling?action=return`,
 * - edycja klienta z `MudChipField` i danymi B2B (`Nazwa firmy` + walidacja/normalizacja `NIP`), wystawienie faktury VAT
 *   oraz weryfikacja eksportu KSeF FA(3) XML (`<NIP>` w `<Podmiot2>`), PDF i rejestru CSV,
 * - dynamiczne `<PageTitle>`, responsywna nawigacja desktopowa `md:flex`, strona `/Error` oraz skany `axe-core` WCAG 2.1 AA
 *   w trybie ciemnym na widokach z wykresami `MudChart<double>` (`/admin/reports`, `/admin/contracts`, `/admin/contract-template`).
 */
test.describe.serial('Deep UI/UX, MudBlazor 9.14 ecosystem & B2B KSeF FA(3)', () => {
  test.setTimeout(60_000);

  test('mudblazor9-schedule-planner-and-products-combobox: planer Heron.MudCalendar, filtr MudComboBox i deep-linki skanera działają end-to-end', async ({
    page,
  }) => {
    await signInAsDemo(page);

    // 1. Kalendarz (/admin/schedule) — przełączenie na widok Planer (Heron.MudCalendar) + skan WCAG 2.1 AA
    await page.goto('/admin/schedule', { waitUntil: 'domcontentloaded' });
    await waitForBlazorReady(page);
    await expect(page).toHaveTitle(/Kalendarz rezerwacji — RentSpot/);

    const plannerBtn = page.getByTestId('schedule-view-planner');
    await expect(plannerBtn).toBeVisible({ timeout: 15_000 });
    await act(page, () => plannerBtn.click());

    const plannerSurface = page.getByTestId('schedule-planner-surface');
    await expect(plannerSurface).toBeVisible({ timeout: 15_000 });
    await expect(plannerSurface.locator('.rs-cal-event').first()).toBeVisible({ timeout: 15_000 });

    const plannerAxe = await new AxeBuilder({ page })
      .withTags(['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa'])
      .analyze();
    const plannerBlocking = plannerAxe.violations.filter(
      (v) => v.impact === 'critical' || v.impact === 'serious',
    );
    expect(plannerBlocking).toEqual([]);

    await page.screenshot({
      path: e2eShotPath('deep-ui-ux/mud9-schedule-planner.png'),
      fullPage: true,
    });

    // 2. Produkty (/admin/products) — wielokrotny filtr kategorii MudComboBox oraz deep-link ?tab=service
    await page.goto('/admin/products', { waitUntil: 'domcontentloaded' });
    await waitForBlazorReady(page);
    await expect(page.getByTestId('admin-products-category-combobox')).toBeVisible({
      timeout: 15_000,
    });

    await page.goto('/admin/products?tab=service', { waitUntil: 'domcontentloaded' });
    await waitForBlazorReady(page);
    await expect(page.getByTestId('products-context-filter')).toBeVisible({ timeout: 15_000 });

    // 3. Wydania/Zwroty (/admin/equipment-handling?action=return) — aktywacja zakładki zwrotów ze skanera
    await page.goto('/admin/equipment-handling?action=return', { waitUntil: 'domcontentloaded' });
    await waitForBlazorReady(page);
    await expect(page.getByText(/Wypożyczenia oczekujące na zwrot|Przyjmij zwrot/i).first()).toBeVisible({
      timeout: 15_000,
    });
  });

  test('mudblazor9-customer-chipfield-b2b-invoice-and-ksef-xml: edycja tagów MudChipField i NIP firmy generuje fakturę B2B z <NIP> w KSeF FA(3)', async ({
    page,
  }) => {
    await signInAsDemo(page);

    // 1. Odczytaj nazwisko klienta z pierwszego nieopisanego fakturą wynajmu na /admin/payments
    await page.goto('/admin/payments', { waitUntil: 'domcontentloaded' });
    await waitForBlazorReady(page);

    const uninvoicedRow = page
      .locator('tr')
      .filter({ has: page.getByTestId('payments-issue-invoice') })
      .first();
    await expect(uninvoicedRow).toBeVisible({ timeout: 15_000 });

    const customerName = (
      await uninvoicedRow.locator('td[data-label="Klient"]').innerText()
    ).trim();
    expect(customerName.length).toBeGreaterThan(2);

    // 2. Uzupełnij dane B2B (Nazwa firmy + NIP z prefiksem PL i myślnikami) oraz tag VIP w MudChipField
    await page.goto('/admin/customers', { waitUntil: 'domcontentloaded' });
    await waitForBlazorReady(page);

    const searchInput = page.getByPlaceholder(/Wyszukaj klienta/i);
    await expect(searchInput).toBeVisible({ timeout: 15_000 });
    await searchInput.fill(customerName);
    await settle(page).catch(() => {});

    const card = page.locator('.customer-card').filter({ hasText: customerName }).first();
    await expect(card).toBeVisible({ timeout: 15_000 });
    await act(page, () => card.getByRole('button', { name: /Edytuj/i }).click());

    const dialog = page.locator('.mud-dialog').first();
    await expect(dialog).toBeVisible({ timeout: 10_000 });
    await expect(dialog.getByTestId('customer-tags-chipfield')).toBeVisible();

    const vipChip = dialog.locator('.mud-chip').filter({ hasText: /^VIP$/ }).first();
    await act(page, () => vipChip.click());
    await expect(dialog.getByTestId('customer-tags-chipfield')).toContainText('VIP');

    await dialog
      .getByLabel(/Nazwa firmy \(faktura VAT\)/i)
      .fill('Górska Akademia Narciarska Sp. z o.o.');
    await dialog.getByLabel(/NIP firmy/i).fill('PL 526-104-08-28');
    await settle(page).catch(() => {});

    await act(page, () => dialog.getByRole('button', { name: /Zapisz/i }).click());
    await expect(dialog).toBeHidden({ timeout: 10_000 });

    // 3. Wystaw fakturę VAT dla tego klienta i zweryfikuj KSeF FA(3) XML (<NIP>5261040828</NIP>), PDF oraz CSV
    await page.goto('/admin/payments', { waitUntil: 'domcontentloaded' });
    await waitForBlazorReady(page);

    const targetRow = page
      .locator('tr')
      .filter({ hasText: customerName })
      .filter({ has: page.getByTestId('payments-issue-invoice') })
      .first();
    await expect(targetRow).toBeVisible({ timeout: 15_000 });
    await act(page, () => targetRow.getByTestId('payments-issue-invoice').click());

    const ksefLink = page
      .locator('tr')
      .filter({ hasText: customerName })
      .getByTestId('payments-download-ksef-xml')
      .first();
    await expect(ksefLink).toBeVisible({ timeout: 15_000 });

    const ksefHref = await ksefLink.getAttribute('href');
    expect(ksefHref).toMatch(/^\/api\/invoices\/[0-9a-f-]+\/ksef-xml$/i);

    const xmlResp = await page.request.get(ksefHref!);
    expect(xmlResp.status()).toBe(200);
    const xmlText = await xmlResp.text();
    expect(xmlText).toContain('<NIP>5261040828</NIP>');
    expect(xmlText).toContain('<Nazwa>Górska Akademia Narciarska Sp. z o.o.</Nazwa>');
    expect(xmlText).not.toContain('<BrakID>');

    const pdfHref = ksefHref!.replace(/\/ksef-xml$/i, '/pdf');
    const pdfResp = await page.request.get(pdfHref);
    expect(pdfResp.status()).toBe(200);
    expect(pdfResp.headers()['content-type']).toContain('application/pdf');
    const pdfBytes = await pdfResp.body();
    expect(pdfBytes.subarray(0, 5).toString('ascii')).toBe('%PDF-');

    const csvResp = await page.request.get('/api/invoices/export-csv');
    expect(csvResp.status()).toBe(200);
    const csvText = await csvResp.text();
    expect(csvText).toContain(';NipNabywcy;NazwaFirmyNabywcy');
    expect(csvText).toContain(';5261040828;Górska Akademia Narciarska Sp. z o.o.');
  });

  test('customer-responsive-nav-error-page-and-dark-a11y: nawigacja md:flex, tytuły stron, /Error oraz wykresy MudChart 9 w Dark Mode spełniają WCAG 2.1 AA', async ({
    page,
  }) => {
    await page.setViewportSize({ width: 1440, height: 900 });

    // 1. Publiczna strona główna i katalog — widoczna nawigacja desktopowa md:flex oraz dynamiczny <PageTitle>
    await page.goto('/home', { waitUntil: 'domcontentloaded' });
    await waitForCustomerPageReady(page);
    await expect(page.locator('header a[href="products"]').first()).toBeVisible();
    await expect(page.locator('header a[href="map"]').first()).toBeVisible();
    await expect(page.locator('header a[href="select-tenant"]').first()).toBeVisible();
    await expect(page.locator('header a[href="contact"]').first()).toBeVisible();

    await page.goto('/products', { waitUntil: 'domcontentloaded' });
    await waitForCustomerPageReady(page);
    await expect(page).toHaveTitle(/RentSpot — Katalog produktów/);

    // 2. Strona błędu (/Error) — spójny układ RentSpot i 0 błędów dostępności WCAG 2.1 AA
    const errResp = await page.goto('/Error', { waitUntil: 'domcontentloaded' });
    expect(errResp?.status()).toBe(200);
    await expect(page.getByRole('heading', { level: 1 })).toContainText(/Coś poszło nie tak/i);
    await expect(page.locator('.auth-subtitle')).toContainText(/wystąpił nieoczekiwany błąd/i);
    const errAxe = await new AxeBuilder({ page })
      .withTags(['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa'])
      .analyze();
    expect(
      errAxe.violations.filter((v) => v.impact === 'critical' || v.impact === 'serious'),
    ).toEqual([]);

    // 3. Dark Mode w panelu partnera — skan WCAG 2.1 AA na Raportach (MudChart<double> Line + Donut), Umowach i Szablonie umowy
    await signInAsDemo(page);
    await setDarkMode(page, true);

    for (const route of ['/admin/reports', '/admin/contracts', '/admin/contract-template']) {
      const resp = await page.goto(route, { waitUntil: 'domcontentloaded' });
      expect(resp?.status()).toBe(200);
      await waitForBlazorReady(page);

      if (route === '/admin/contract-template') {
        await expect(page.getByText('{{CustomerCompanyName}}')).toBeVisible();
        await expect(page.getByText('{{CustomerNIP}}')).toBeVisible();
      }

      const darkAxe = await new AxeBuilder({ page })
        .withTags(['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa'])
        .analyze();
      const darkBlocking = darkAxe.violations.filter(
        (v) => v.impact === 'critical' || v.impact === 'serious',
      );
      expect(darkBlocking, `Naruszenia WCAG 2.1 AA w Dark Mode na ${route}`).toEqual([]);
    }
  });
});

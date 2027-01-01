import { devices } from '@playwright/test';
import { test, expect, act, settle } from '../kombajn-fixture.mjs';
import { e2eShotPath, signInAsDemo, waitForBlazorReady, waitForCustomerPageReady } from '../helpers/demo';

// Emulacja iPhone 14 na silniku projektu (bez wymuszania WebKit przy browsers = ["chromium"])
const { defaultBrowserType: _ignoredBrowserType, ...iPhone14Viewport } = devices['iPhone 14'];
test.use(iPhone14Viewport);

test.describe('Mobile viewport — iPhone 14', () => {
  test.setTimeout(60_000);

  const pages: Array<{ path: string; key: string }> = [
    { path: '/dashboard', key: 'dashboard' },
    { path: '/admin/rentals', key: 'rentals' },
    { path: '/admin/payments', key: 'payments' },
    { path: '/admin/contracts', key: 'contracts' },
    { path: '/admin/customers', key: 'customers' },
    { path: '/admin/products', key: 'products' },
    { path: '/admin/goods', key: 'goods' },
    { path: '/admin/sales', key: 'sales' },
    { path: '/admin/visibility', key: 'visibility' },
    { path: '/admin/equipment-handling', key: 'equipment-handling' },
    { path: '/admin/schedule', key: 'schedule' },
    { path: '/admin/company-settings', key: 'company-settings' },
    { path: '/admin/ai-settings', key: 'ai-settings' },
  ];

  for (const { path, key } of pages) {
    test(`no horizontal scroll on ${key}`, async ({ page, viewport }) => {
      test.setTimeout(60_000);

      await signInAsDemo(page);

      await page.goto(path, { waitUntil: 'domcontentloaded' });
      await waitForBlazorReady(page);

      const viewportWidth = viewport?.width ?? 390;
      const scrollWidth = await page.evaluate(() => document.documentElement.scrollWidth);
      const clientWidth = await page.evaluate(() => document.documentElement.clientWidth);

      await expect(page.locator('.rs-appbar')).toBeVisible();

      expect(
        scrollWidth,
        `Horizontal overflow on ${path}: scrollWidth=${scrollWidth} viewport=${viewportWidth} client=${clientWidth}`,
      ).toBeLessThanOrEqual(viewportWidth + 2);

      await page.screenshot({
        path: e2eShotPath(`mobile-${key}.png`),
        animations: 'disabled',
        fullPage: false,
      });
    });
  }

  test('CustomerEditDialog renders cleanly on mobile', async ({ page }) => {
    test.setTimeout(60_000);

    await signInAsDemo(page);

    await page.goto('/admin/customers', { waitUntil: 'domcontentloaded' });
    await waitForBlazorReady(page);

    const addCandidates = [
      page.getByRole('button', { name: /dodaj klienta/i }),
      page.getByRole('button', { name: /nowy klient/i }),
      page.getByRole('link', { name: /dodaj klienta/i }),
      page.getByRole('link', { name: /nowy klient/i }),
      page.getByRole('button', { name: /dodaj/i }),
      page.locator('button:has(.mud-icon-button-label), .mud-fab').first(),
    ];

    let clicked = false;
    for (const cand of addCandidates) {
      const first = cand.first();
      if (await first.isVisible({ timeout: 1_500 }).catch(() => false)) {
        await act(page, () => first.click({ timeout: 3_000 }));
        clicked = true;
        break;
      }
    }

    if (!clicked) {
      const fab = page.locator('.mud-fab, button:has-text("+")').first();
      if (await fab.isVisible({ timeout: 2_000 }).catch(() => false)) {
        await act(page, () => fab.click());
        clicked = true;
      }
    }

    expect(clicked, 'Nie udało się znaleźć przycisku dodawania klienta').toBeTruthy();

    const dialog = page.locator('.mud-dialog, [role="dialog"]').first();
    await expect(dialog).toBeVisible({ timeout: 10_000 });

    const expectedFields = [
      /imię|imie|name/i,
      /email|e-mail/i,
      /telefon|phone/i,
      /(nr|numer)\s*dokumentu|dokument/i,
      /adres|address/i,
      /notatki|notes/i,
    ];

    const dialogScrollWidth = await dialog.evaluate((el) => (el as HTMLElement).scrollWidth);
    const dialogClientWidth = await dialog.evaluate((el) => (el as HTMLElement).clientWidth);

    expect(
      dialogScrollWidth,
      `Dialog horizontal overflow: scroll=${dialogScrollWidth} client=${dialogClientWidth}`,
    ).toBeLessThanOrEqual(dialogClientWidth + 2);

    let fieldsFound = 0;
    for (const pattern of expectedFields) {
      const byLabel = dialog.getByLabel(pattern).first();
      const byText = dialog.getByText(pattern).first();
      const byPlaceholder = dialog.getByPlaceholder(pattern).first();

      const exists =
        (await byLabel.count().catch(() => 0)) > 0 ||
        (await byText.count().catch(() => 0)) > 0 ||
        (await byPlaceholder.count().catch(() => 0)) > 0;

      if (exists) {
        fieldsFound++;
      }
    }

    expect(
      fieldsFound,
      `Oczekiwano przynajmniej 3 pól formularza, znaleziono ${fieldsFound}`,
    ).toBeGreaterThanOrEqual(3);

    await page.screenshot({
      path: e2eShotPath('customer-dialog-mobile.png'),
      fullPage: false,
    });
  });

  const customerMobilePages: Array<{ path: string; key: string }> = [
    { path: '/home', key: 'customer-home' },
    { path: '/products', key: 'customer-products' },
    { path: '/select-tenant', key: 'customer-select-tenant' },
    { path: '/contact', key: 'customer-contact' },
    { path: '/login', key: 'customer-login' },
    { path: '/register', key: 'customer-register' },
    { path: '/guest-access', key: 'customer-guest-access' },
    { path: '/cart', key: 'customer-cart' },
  ];

  for (const { path, key } of customerMobilePages) {
    test(`no horizontal scroll on ${key}`, async ({ page, viewport }) => {
      test.setTimeout(60_000);

      const resp = await page.goto(path, { waitUntil: 'domcontentloaded' });
      expect(resp?.ok(), `Oczekiwano 2xx dla ${path}`).toBeTruthy();
      await waitForCustomerPageReady(page);
      await page.waitForLoadState('load');
      await page.evaluate(async () => {
        await document.fonts.ready;
        const visible = [...document.images].filter(image => {
          const box = image.getBoundingClientRect();
          return image.currentSrc && box.width && box.height && box.top < innerHeight && box.bottom > 0;
        });
        await Promise.all(visible.map(image => image.decode()));
        await new Promise<void>(resolve => requestAnimationFrame(() => requestAnimationFrame(() => resolve())));
      });

      const viewportWidth = viewport?.width ?? 390;
      const scrollWidth = await page.evaluate(() => document.documentElement.scrollWidth);
      const clientWidth = await page.evaluate(() => document.documentElement.clientWidth);

      expect(
        scrollWidth,
        `Horizontal overflow on ${path}: scrollWidth=${scrollWidth} viewport=${viewportWidth} client=${clientWidth}`,
      ).toBeLessThanOrEqual(viewportWidth + 2);

      await page.screenshot({
        path: e2eShotPath(`mobile-${key}.png`),
        animations: 'disabled',
        fullPage: false,
      });
    });
  }
});

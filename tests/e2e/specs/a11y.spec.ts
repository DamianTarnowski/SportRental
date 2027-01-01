import type { Page } from '@playwright/test';
import AxeBuilder from '@axe-core/playwright';
import { test, expect, settle } from '../kombajn-fixture.mjs';
import { e2eShotPath, signInAsDemo, waitForBlazorReady } from '../helpers/demo';

type AxeViolation = {
  id: string;
  impact?: string | null;
  description: string;
  help: string;
  helpUrl: string;
  nodes: Array<{ html?: string; target?: string[] }>;
};

async function scanPageWcag21AA(page: Page, url: string, pageName: string, requireAdminCircuit: boolean) {
  const resp = await page.goto(url, { waitUntil: 'domcontentloaded', timeout: 30_000 });
  expect(resp, `Brak odpowiedzi dla ${url}`).not.toBeNull();
  expect(resp!.ok(), `Oczekiwano HTTP 2xx dla ${url}, otrzymano ${resp!.status()}`).toBeTruthy();

  if (requireAdminCircuit) {
    await waitForBlazorReady(page);
  } else {
    await page.locator('main, body').first().waitFor({ state: 'visible', timeout: 15_000 });
    const hasClientHydrationMarker =
      (await page.locator('[data-sr-interactive], [data-sr-nav-interactive]').count()) > 0;
    if (hasClientHydrationMarker) {
      await page
        .locator('[data-sr-interactive="true"], [data-sr-nav-interactive="true"]')
        .first()
        .waitFor({ state: 'attached', timeout: 12_000 })
        .catch(() => {});
    }
    if ((await page.locator('[data-kombajn-ready]').count()) > 0) {
      await settle(page).catch(() => {});
    }
  }

  const results = await new AxeBuilder({ page })
    .withTags(['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa'])
    .analyze();

  const violations = results.violations as AxeViolation[];
  const blocking = violations.filter((v) => v.impact === 'critical' || v.impact === 'serious');

  const safe = pageName.replace(/[^a-z0-9-]/gi, '_').toLowerCase();
  await page.screenshot({
    path: e2eShotPath(`a11y-${safe}.png`),
    fullPage: true,
  });

  expect(
    blocking,
    `Wykryto błędy dostępności WCAG 2.1 AA (critical/serious) na ${pageName} (${url}):\n` +
      blocking
        .map(
          (v) =>
            `[${v.impact}] ${v.id}: ${v.help} (${v.nodes.length} el.) -> ${v.nodes
              .slice(0, 3)
              .map((n) => (n.target ?? []).join(' '))
              .join(' | ')}`,
        )
        .join('\n'),
  ).toEqual([]);
}

test.describe('Accessibility scans (axe-core WCAG 2.1 AA)', () => {
  test.setTimeout(60_000);

  const authPages: { url: string; name: string }[] = [
    { url: '/dashboard', name: 'Dashboard' },
    { url: '/admin/rentals', name: 'Rentals' },
    { url: '/admin/payments', name: 'Payments' },
    { url: '/admin/contracts', name: 'Contracts' },
    { url: '/admin/products', name: 'Products' },
    { url: '/admin/goods', name: 'Goods' },
    { url: '/admin/sales', name: 'Sales' },
    { url: '/admin/visibility', name: 'Visibility' },
    { url: '/admin/customers', name: 'Customers' },
    { url: '/admin/business-hours', name: 'BusinessHours' },
    { url: '/admin/employees', name: 'Employees' },
    { url: '/admin/discount-codes', name: 'DiscountCodes' },
    { url: '/admin/vouchers', name: 'Vouchers' },
    { url: '/admin/pricing', name: 'PricingRules' },
    { url: '/admin/google-calendar', name: 'GoogleCalendar' },
    { url: '/admin/barcode-scanner', name: 'BarcodeScanner' },
    { url: '/admin/schedule', name: 'Schedule' },
    { url: '/admin/company-settings', name: 'CompanySettings' },
    { url: '/admin/ai-settings', name: 'AiChatSettings' },
  ];

  for (const p of authPages) {
    test(`a11y scan: ${p.name} (${p.url})`, async ({ page }) => {
      test.setTimeout(60_000);
      await signInAsDemo(page);
      await scanPageWcag21AA(page, p.url, p.name, true);
    });
  }

  test('a11y scan: Login (unauthenticated)', async ({ page }) => {
    test.setTimeout(60_000);
    await scanPageWcag21AA(page, '/Account/Login', 'Login', false);
  });

  test('a11y scan: Public Home (/home)', async ({ page }) => {
    test.setTimeout(60_000);
    await scanPageWcag21AA(page, '/home', 'PublicHome', false);
  });

  const customerPages: { url: string; name: string }[] = [
    { url: '/products', name: 'CustomerCatalog' },
    { url: '/goods', name: 'CustomerGoods' },
    { url: '/checkout/goods', name: 'CustomerGoodsCheckout' },
    { url: '/wypozyczalnie', name: 'CustomerShops' },
    { url: '/select-tenant', name: 'CustomerSelectTenant' },
    { url: '/map', name: 'CustomerMap' },
    { url: '/contact', name: 'CustomerContact' },
    { url: '/reviews', name: 'CustomerReviews' },
    { url: '/terms', name: 'CustomerTerms' },
    { url: '/privacy', name: 'CustomerPrivacy' },
    { url: '/login', name: 'CustomerLogin' },
    { url: '/register', name: 'CustomerRegister' },
    { url: '/guest-access', name: 'CustomerGuestAccess' },
    { url: '/cart', name: 'CustomerCart' },
    { url: '/checkout', name: 'CustomerCheckout' },
  ];

  for (const p of customerPages) {
    test(`a11y scan: ${p.name} (${p.url})`, async ({ page }) => {
      test.setTimeout(60_000);
      await scanPageWcag21AA(page, p.url, p.name, false);
    });
  }
});

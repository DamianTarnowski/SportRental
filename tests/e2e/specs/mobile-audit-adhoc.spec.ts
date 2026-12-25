import { devices, type Page } from '@playwright/test';
import { test, expect, act } from '../kombajn-fixture.mjs';
import { e2eShotPath, signInAsDemo, waitForBlazorReady, setDarkMode } from '../helpers/demo';

const { defaultBrowserType: _ignoredBrowserType, ...iPhone14Viewport } = devices['iPhone 14'];
test.use(iPhone14Viewport);

const PAGES = [
  { path: '/dashboard', name: 'dashboard' },
  { path: '/admin/rentals', name: 'rentals' },
  { path: '/admin/payments', name: 'payments' },
  { path: '/admin/contracts', name: 'contracts' },
  { path: '/admin/customers', name: 'customers' },
  { path: '/admin/products', name: 'products' },
  { path: '/admin/equipment-handling', name: 'equipment-handling' },
  { path: '/admin/schedule', name: 'schedule' },
  { path: '/admin/reports', name: 'reports' },
  { path: '/admin/company-settings', name: 'company-settings' },
];

async function checkPages(page: Page, theme: 'dark' | 'light') {
  await signInAsDemo(page);
  if (theme === 'dark') await setDarkMode(page, true);
  for (const p of PAGES) {
    await test.step(p.name, async () => {
      const response = await page.goto(p.path, { waitUntil: 'domcontentloaded' });
      expect(response?.ok()).toBe(true);
      await waitForBlazorReady(page);
      await expect(page.getByRole('heading', { level: 1 })).toHaveCount(1);
      await expect(page.locator('.rs-appbar')).toBeVisible();
      const clipped = await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth);
      expect(clipped, p.path).toBeLessThanOrEqual(1);
      await page.screenshot({ path: e2eShotPath(`mobile-audit/${theme}-${p.name}.png`), animations: 'disabled' });
    });
  }
}

test.describe('Mobile audit — light mode', () => {
  test('all pages light', async ({ page }) => {
    test.setTimeout(180_000);
    await checkPages(page, 'light');
  });

  test('open hamburger menu', async ({ page }) => {
    await signInAsDemo(page);
    const menu = page.getByRole('button', { name: 'Otwórz/zamknij menu' });
    await act(page, () => menu.click());
    await expect(menu).toHaveAttribute('aria-expanded', 'true');
    await expect(page.locator('.rs-drawer')).toBeInViewport();
    await page.screenshot({ path: e2eShotPath('mobile-audit/light-drawer-open.png'), animations: 'disabled' });
  });

  test('open new rental dialog', async ({ page }) => {
    await signInAsDemo(page);
    await page.goto('/admin/rentals', { waitUntil: 'domcontentloaded' });
    await waitForBlazorReady(page);
    await act(page, () => page.getByRole('button', { name: 'Dodaj wynajem' }).click());
    const dialog = page.locator('.mud-dialog').filter({ hasText: 'Nowy wynajem' });
    await expect(dialog.getByLabel('Wybierz klienta')).toBeVisible();
    await expect(dialog.getByRole('button', { name: 'Utwórz wynajem' })).toBeDisabled();
    await page.screenshot({ path: e2eShotPath('mobile-audit/light-new-rental-dialog.png'), animations: 'disabled' });
  });

  test('open new customer dialog', async ({ page }) => {
    await signInAsDemo(page);
    await page.goto('/admin/customers', { waitUntil: 'domcontentloaded' });
    await waitForBlazorReady(page);
    await act(page, () => page.getByRole('button', { name: /dodaj klienta|nowy klient/i }).first().click());
    await expect(page.locator('.mud-dialog').filter({ hasText: /Nowy klient|Dodaj klienta/i })).toBeVisible();
    await page.screenshot({ path: e2eShotPath('mobile-audit/light-new-customer-dialog.png'), animations: 'disabled' });
  });
});

test.describe('Mobile audit — dark mode', () => {
  test('all pages dark', async ({ page }) => {
    test.setTimeout(180_000);
    await checkPages(page, 'dark');
  });
});

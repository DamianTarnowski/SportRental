import type { Page } from '@playwright/test';
import AxeBuilder from '@axe-core/playwright';
import { test, expect } from '../kombajn-fixture.mjs';
import { signInAsDemo, setDarkMode, waitForBlazorReady } from '../helpers/demo';

async function verifyContrast(page: Page, path: string, staff: boolean) {
  const response = await page.goto(path, { waitUntil: 'domcontentloaded' });
  expect(response?.ok(), path).toBe(true);
  if (staff) {
    await waitForBlazorReady(page);
  } else {
    await expect(page.getByRole('heading', { level: 1 })).toHaveCount(1);
    if (path === '/login' || path === '/home') {
      await page.locator('[data-sr-interactive="true"], [data-sr-nav-interactive="true"]')
        .first().waitFor({ state: 'attached' });
    }
  }

  await page.evaluate(() => document.fonts.ready);
  expect(await page.evaluate(() => matchMedia('(prefers-contrast: more)').matches)).toBe(true);
  const results = await new AxeBuilder({ page })
    .withTags(['wcag2a', 'wcag2aa', 'wcag2aaa', 'wcag21a', 'wcag21aa'])
    .analyze();
  expect(results.passes.some(rule => rule.id === 'color-contrast-enhanced'), path).toBe(true);
  expect(results.violations.map(v => ({
    rule: v.id, elements: v.nodes.slice(0, 3).map(n => [n.target, n.failureSummary]),
  })), path).toEqual([]);
}

test.describe('Zwiększony kontrast', () => {
  test('czytelne rozliczenia i listy partnera w obu motywach', async ({ page }) => {
    test.setTimeout(180_000);
    await page.emulateMedia({ contrast: 'more' });
    await signInAsDemo(page);
    for (const dark of [false, true]) {
      await setDarkMode(page, dark);
      for (const route of ['/dashboard', '/admin/rentals', '/admin/payments', '/admin/products', '/admin/customers']) {
        await test.step(`${dark ? 'Ciemny' : 'Jasny'} · ${route}`, () => verifyContrast(page, route, true));
      }
    }
  });

  test('czytelne wejście do serwisu i logowanie klienta', async ({ page }) => {
    test.setTimeout(90_000);
    await page.emulateMedia({ contrast: 'more' });
    for (const route of ['/', '/home', '/login', '/Account/Login']) {
      await test.step(route, () => verifyContrast(page, route, false));
    }
  });
});

import type { Page } from '@playwright/test';
import AxeBuilder from '@axe-core/playwright';
import { test, expect, act, settle } from '../kombajn-fixture.mjs';
import { setDarkMode, signInAsDemo, waitForBlazorReady } from '../helpers/demo';

async function open(page: Page, path: string) {
  await page.goto(path, { waitUntil: 'domcontentloaded' });
  await waitForBlazorReady(page);
}

function dayNumber(text: string) {
  expect(text).toMatch(/^\d{2}\.\d{2}\.\d{4}$/);
  const [day, month, year] = text.split('.').map(Number);
  return Date.UTC(year, month - 1, day) / 86_400_000;
}

async function checkNarrowPage(page: Page) {
  const clipped = await page.evaluate(() => {
    const targets = [document.documentElement, ...document.querySelectorAll(
      '.mud-main-content, .mud-table-container, .mud-card-content, .rs-voucher-code, .rs-voucher-recipient',
    )];
    return targets.filter(e => e.clientWidth > 0 && e.scrollWidth > e.clientWidth + 1)
      .map(e => [e.className, e.clientWidth, e.scrollWidth]);
  });
  expect(clipped).toEqual([]);
  const axe = await new AxeBuilder({ page })
    .withTags(['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa']).analyze();
  expect(axe.violations.map(v => [v.id, v.nodes.map(n => n.target)])).toEqual([]);
}

test.describe('Nawigacja partnera', () => {
  test('po rozszerzeniu okna menu boczne wraca bez odświeżenia strony', async ({ page }) => {
    await page.setViewportSize({ width: 320, height: 800 });
    await signInAsDemo(page);
    const menu = page.getByRole('button', { name: 'Otwórz/zamknij menu' });
    const drawer = page.locator('.rs-drawer');
    await expect(menu).toBeVisible();
    await expect(menu).toHaveAttribute('aria-expanded', 'false');
    await act(page, () => menu.click());
    await expect(drawer).toBeInViewport();
    await expect(menu).toHaveAttribute('aria-expanded', 'true');
    await drawer.getByRole('link', { name: 'Wynajmy', exact: true }).click();
    await waitForBlazorReady(page);
    await expect(page).toHaveURL(/\/admin\/rentals$/);
    await expect(drawer).not.toBeInViewport();
    await checkNarrowPage(page);

    for (const width of [1440, 390, 1280]) {
      await page.setViewportSize({ width, height: 900 });
      if (width > 959) {
        await expect(menu).toBeHidden();
        await expect(drawer).toBeInViewport();
        await expect(drawer.getByRole('link', { name: 'Płatności', exact: true })).toBeVisible();
      } else {
        await expect(menu).toBeVisible();
        await expect(drawer).not.toBeInViewport();
      }
    }
    await drawer.getByRole('link', { name: 'Płatności', exact: true }).click();
    await expect(page).toHaveURL(/\/admin\/payments$/);
  });

  test('tydzień kalendarza nie powtarza dnia, a kliknięcie miesiąca otwiera wybraną datę', async ({ page }) => {
    await signInAsDemo(page);
    await open(page, '/admin/schedule');
    const start = page.getByLabel('Data od', { exact: true });
    const end = page.getByLabel('Data do', { exact: true });
    const first = dayNumber(await start.inputValue());
    expect(dayNumber(await end.inputValue())).toBe(first + 6);
    await act(page, () => page.getByRole('button', { name: 'Następny okres' }).click());
    expect(dayNumber(await start.inputValue())).toBe(first + 7);
    expect(dayNumber(await end.inputValue())).toBe(first + 13);
    await act(page, () => page.getByRole('button', { name: 'Miesiąc', exact: true }).click());
    const cell = page.locator('button[data-day$="-03"]');
    await expect(cell).toHaveCount(1);
    const label = (await cell.getAttribute('aria-label'))!.split(',')[0];
    const expected = (await cell.getAttribute('data-day'))!.split('-').reverse().join('.');
    await act(page, () => cell.press('Enter'));
    const dialog = page.locator('.mud-dialog').filter({ hasText: 'Zdarzenia i statusy dla wybranego dnia' });
    await expect(dialog).toContainText(label);
    await act(page, () => dialog.getByRole('button', { name: 'Pokaż dzień w pełnym widoku' }).click());
    await expect(dialog).toBeHidden();
    await expect(start).toHaveValue(expected);
    await expect(end).toHaveValue(expected);
    await act(page, () => page.getByRole('button', { name: 'Dzisiaj', exact: true }).click());
    expect(dayNumber(await start.inputValue())).toBe(first);
    expect(dayNumber(await end.inputValue())).toBe(first);
  });

  test('na 320 px można przeczytać kalendarz i pełny kod vouchera', async ({ page }) => {
    test.setTimeout(90_000);
    await page.setViewportSize({ width: 320, height: 800 });
    await signInAsDemo(page);
    await setDarkMode(page, true);
    await open(page, '/admin/schedule');
    await expect(page.locator('.rs-scheduled-rental').first()).toBeVisible();
    await expect(page.locator('.rs-schedule-info').filter({ hasText: /Zwrot 12:30/i }).first()).toBeVisible();
    await checkNarrowPage(page);
    const plan = page.getByRole('button', { name: /^Plan dnia / }).first();
    const date = await plan.getAttribute('data-day-plan');
    expect(date).toMatch(/^\d{4}-\d{2}-\d{2}$/);
    await act(page, () => plan.press('Enter'));
    const dialog = page.locator('.mud-dialog').filter({ hasText: 'Zdarzenia i statusy dla wybranego dnia' });
    await expect(dialog.getByTestId('schedule-day-rows')).toBeVisible();
    await expect(dialog.getByRole('tabpanel').locator('.day-booking').first()).toBeVisible();
    await checkNarrowPage(page);
    await act(page, () => dialog.getByRole('button', { name: 'Zamknij', exact: true }).last().click());
    await expect(dialog).toBeHidden();
    const first = page.locator('a.rs-scheduled-rental').first();
    const id = (await first.getAttribute('href'))!.split('focus=')[1];
    await first.click();
    await waitForBlazorReady(page);
    await expect(page.locator('[data-rental-id]')).toHaveAttribute('data-rental-id', id);

    await open(page, '/admin/vouchers');
    await expect(page.getByTestId('vouchers-table')).toBeVisible();
    await expect(page.locator('.rs-voucher-code').first()).toContainText('VCH-');
    await checkNarrowPage(page);
    await settle(page);
  });
});

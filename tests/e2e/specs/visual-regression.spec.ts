import type { Page } from '@playwright/test';
import { test, expect, act, settle } from '../kombajn-fixture.mjs';
import { signInAsDemo, waitForBlazorReady, setDarkMode } from '../helpers/demo';

// Run with kombajn up --zegar 2027-01-15T08:30:00Z. The date comes from
// the host's business clock, including the freshly seeded demo reservations.
const BUSINESS_DAY = '2027-01-15';
const CLOCK_HINT = 'Start the visual QA instance with --zegar 2027-01-15T08:30:00Z';
const SCREENSHOT_OPTS = {
  animations: 'disabled' as const,
  fullPage: true,
  maxDiffPixelRatio: 0.02,
};

async function gotoAndSettle(page: Page, url: string): Promise<void> {
  const response = await page.goto(url, { waitUntil: 'domcontentloaded' });
  expect(response?.ok(), url).toBe(true);
  await waitForBlazorReady(page);
  await page.addStyleTag({ content: `
    *, *::before, *::after {
      animation-duration: 0s !important;
      animation-delay: 0s !important;
      transition-duration: 0s !important;
      transition-delay: 0s !important;
      caret-color: transparent !important;
    }
    .rs-demo-chip { visibility: hidden !important; }
    .mud-snackbar-container { display: none !important; }
  ` });
  await page.evaluate(async () => {
    await document.fonts.ready;
    window.scrollTo({ top: 0, behavior: 'instant' });
  });
  await settle(page);
}

async function newCustomer(page: Page) {
  await gotoAndSettle(page, '/admin/customers');
  const button = page.getByRole('button', { name: /^(Nowy klient|Dodaj klienta)$/ });
  await expect(button).toHaveCount(1);
  await act(page, () => button.click());
  const dialog = page.locator('.mud-dialog').filter({ hasText: 'Nowy klient' });
  await expect(dialog.getByLabel(/Imię i nazwisko/)).toBeVisible();
}

test.describe('Visual regression — desktop baselines', () => {
  test.setTimeout(60_000);

  test.beforeEach(async ({ page }) => {
    await signInAsDemo(page);
  });

  test('dashboard-baseline', async ({ page }) => {
    await gotoAndSettle(page, '/dashboard');
    await expect(page.locator('.rs-kpi-card')).toHaveCount(8);
    await expect(page.getByTestId('dashboard-event')).toHaveCount(4);
    await expect(page.locator('.rs-dash-hero time'), CLOCK_HINT).toHaveAttribute('datetime', BUSINESS_DAY);
    await expect(page).toHaveScreenshot('dashboard.png', SCREENSHOT_OPTS);
  });

  test('payments-empty-list', async ({ page }) => {
    await gotoAndSettle(page, '/admin/payments');
    await expect(page.locator('.rs-pay-kpi')).toHaveCount(4);
    const allFilter = page.locator('.rs-payments-filters .mud-chip').filter({ hasText: /Wszystkie/ });
    await act(page, () => allFilter.click());
    await expect(page.locator('a.rs-pay-link')).toHaveCount(20);
    const balances = page.locator('.rs-pay-breakdown').filter({ hasText: 'Pozostało' });
    await expect(balances).toHaveCount(3);
    const separated = await balances.evaluateAll(cells => cells.every(cell => {
      const paid = cell.querySelector('.rs-pay-price');
      const due = [...cell.children].find(el => el.textContent?.includes('Pozostało'));
      if (!paid || !due || !paid.clientHeight || !due.clientHeight) return false;
      return paid.getBoundingClientRect().bottom <= due.getBoundingClientRect().top &&
        cell.scrollWidth <= cell.clientWidth + 1;
    }));
    expect(separated, 'Kwota pozostała do zapłaty powinna mieścić się pod kwotą wpłaconą').toBe(true);
    await expect(page).toHaveScreenshot('payments-empty-list.png', SCREENSHOT_OPTS);
    await act(page, () => page.getByLabel(/Szukaj płatności po kliencie/).fill('Brak takiego klienta 000'));
    await expect(page.getByText('Brak płatności pasujących do filtra.')).toBeVisible();
  });

  test('contracts-page-baseline', async ({ page }) => {
    await gotoAndSettle(page, '/admin/contracts');
    await expect(page.getByRole('heading', { name: 'Umowy' })).toBeVisible();
    await expect(page.locator('td[data-label="Numer"]').first()).toBeVisible();
    await expect(page).toHaveScreenshot('contracts-page.png', SCREENSHOT_OPTS);
  });

  test('schedule-month-view', async ({ page }) => {
    await gotoAndSettle(page, '/admin/schedule');
    await act(page, () => page.getByRole('button', { name: 'Miesiąc', exact: true }).click());
    await expect(page.locator('.rs-month-grid')).toBeVisible();
    const today = page.locator('.rs-month-cell-today');
    await expect(today).toBeVisible();
    await expect(today, CLOCK_HINT).toHaveAttribute('data-day', BUSINESS_DAY);
    const feedAddress = page.getByLabel('Adres kanału iCal (.ics)');
    await expect(feedAddress).toBeVisible();
    // Never include a signed subscription URL in an image checked into the repository.
    await expect(page).toHaveScreenshot('schedule-month-view.png', {
      ...SCREENSHOT_OPTS, mask: [feedAddress], maskColor: '#CED7EB',
    });
  });

  test('rental-edit-dialog', async ({ page }) => {
    await gotoAndSettle(page, '/admin/rentals');
    await act(page, () => page.getByRole('button', { name: 'Nowy wynajem' }).click());
    const dialog = page.locator('.mud-dialog').filter({ hasText: 'Nowy wynajem' });
    await expect(dialog.getByTestId('rental-equipment-picker')).toBeVisible();
    await expect(page).toHaveScreenshot('rental-edit-dialog.png', SCREENSHOT_OPTS);
  });

  test('customer-edit-dialog', async ({ page }) => {
    await newCustomer(page);
    await expect(page).toHaveScreenshot('customer-edit-dialog.png', SCREENSHOT_OPTS);
  });

  test('mark-as-paid-dialog', async ({ page }) => {
    await gotoAndSettle(page, '/admin/rentals');
    const mark = page.getByRole('button', { name: 'Oznacz jako opłacone' }).first();
    await expect(mark).toBeVisible();
    await act(page, () => mark.click());
    const dialog = page.locator('.mud-dialog').first();
    await expect(dialog.getByText('Gotówka', { exact: false }).first()).toBeVisible();
    await expect(page).toHaveScreenshot('mark-as-paid-dialog.png', SCREENSHOT_OPTS);
  });

  test('dark-mode-dashboard', async ({ page }) => {
    await setDarkMode(page, true);
    await gotoAndSettle(page, '/dashboard');
    await expect(page.locator('.rs-kpi-card')).toHaveCount(8);
    await expect(page.locator('html[data-theme="dark"], html.mud-theme-dark')).toHaveCount(1);
    await expect(page).toHaveScreenshot('dark-mode-dashboard.png', SCREENSHOT_OPTS);
  });
});

test.describe('Visual regression — mobile baselines', () => {
  test.setTimeout(60_000);

  test.beforeEach(async ({ page }) => {
    await signInAsDemo(page);
  });

  test('mobile-dashboard', async ({ page }) => {
    await gotoAndSettle(page, '/dashboard');
    await expect(page.locator('.rs-kpi-card')).toHaveCount(8);
    await expect(page.getByRole('button', { name: 'Otwórz/zamknij menu' })).toBeVisible();
    await expect(page).toHaveScreenshot('mobile-dashboard.png', SCREENSHOT_OPTS);
  });

  test('mobile-customers-with-dialog', async ({ page }) => {
    await newCustomer(page);
    await expect(page).toHaveScreenshot('mobile-customers-with-dialog.png', SCREENSHOT_OPTS);
  });
});

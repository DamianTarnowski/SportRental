import * as fs from 'node:fs/promises';
import { test, expect, act, settle } from '../kombajn-fixture.mjs';
import { e2eShotPath, signInAsDemo, waitForBlazorReady } from '../helpers/demo';

test.describe.serial('admin-operations', () => {
  test.setTimeout(60_000);

  test.beforeEach(async ({ page }) => {
    await signInAsDemo(page);
  });

  test('business-hours-holiday-exception-crud', async ({ page }) => {
    await page.goto('/admin/business-hours', { waitUntil: 'domcontentloaded' });
    await waitForBlazorReady(page);

    const card = page.getByTestId('business-hours-exceptions-card');
    await expect(card).toBeVisible({ timeout: 15_000 });
    await expect(card.getByText(/Brak zdefiniowanych wyjątków kalendarzowych/i)).toBeVisible();

    const reasonInput = card.getByLabel(/Powód/i);
    await expect(reasonInput).toBeVisible();
    await reasonInput.fill('Święto Trzech Króli');
    await settle(page).catch(() => {});

    const saveBtn = card.getByTestId('add-business-hours-exception');
    await expect(saveBtn).toBeVisible();
    await act(page, () => saveBtn.click());

    await expect(card.getByText('Święto Trzech Króli')).toBeVisible({ timeout: 10_000 });
    await expect(card.locator('.mud-chip').filter({ hasText: 'Zamknięte' }).first()).toBeVisible();

    await page.screenshot({
      path: e2eShotPath('admin-operations/business-hours-exception-added.png'),
      fullPage: true,
    });

    const deleteBtn = card.getByRole('button', { name: /Usuń wyjątek/i }).first();
    await expect(deleteBtn).toBeVisible();
    await act(page, () => deleteBtn.click());

    await expect(card.getByText(/Brak zdefiniowanych wyjątków kalendarzowych/i)).toBeVisible({
      timeout: 10_000,
    });
  });

  test('customers-stats-dialog-and-csv-export', async ({ page }) => {
    await page.goto('/admin/customers', { waitUntil: 'domcontentloaded' });
    await waitForBlazorReady(page);

    await expect(page.locator('.customer-card').first()).toBeVisible({ timeout: 15_000 });

    const statsBtn = page.getByTestId('customers-open-stats').first();
    await expect(statsBtn).toBeVisible();
    await act(page, () => statsBtn.click());

    const dialog = page.locator('.mud-dialog').first();
    await expect(dialog).toBeVisible({ timeout: 10_000 });

    const statsStack = dialog.getByTestId('customer-stats-dialog');
    await expect(statsStack).toBeVisible({ timeout: 10_000 });
    await expect(statsStack.getByText('Wszyscy klienci')).toBeVisible({ timeout: 10_000 });
    await expect(statsStack.getByText(/Top 5 klientów wg wartości wynajmów/i)).toBeVisible();

    await page.screenshot({
      path: e2eShotPath('admin-operations/customer-stats-dialog.png'),
      fullPage: true,
    });

    const closeBtn = dialog.getByRole('button', { name: /Zamknij/i });
    await expect(closeBtn).toBeVisible();
    await act(page, () => closeBtn.click());
    await expect(dialog).toBeHidden({ timeout: 10_000 });
    await settle(page).catch(() => {});

    const downloadPromise = page.waitForEvent('download', { timeout: 15_000 });
    const exportBtn = page.getByTestId('customers-export-csv').first();
    await expect(exportBtn).toBeVisible();
    await act(page, () => exportBtn.click());

    const download = await downloadPromise;
    expect(download.suggestedFilename()).toMatch(/^klienci-\d{8}\.csv$/);

    const downloadedPath = await download.path();
    expect(downloadedPath).not.toBeNull();
    const rawCsv = await fs.readFile(downloadedPath!, 'utf8');
    expect(rawCsv.startsWith('\uFEFF')).toBeTruthy();

    const csvLines = rawCsv
      .replace(/^\uFEFF/, '')
      .trim()
      .split(/\r?\n/);
    expect(csvLines[0]).toBe('Imię i nazwisko;E-mail;Telefon;Adres;Tagi;Data utworzenia');
    expect(csvLines.length).toBeGreaterThanOrEqual(2);
  });
});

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
    expect(csvLines[0]).toBe('Imię i nazwisko;E-mail;Telefon;Adres;Tagi;Data utworzenia;Firma;NIP');
    // The demo has 28 customers. Export covers the entire selection, including
    // the four customers beyond the first page of cards.
    await expect(page.getByTestId('customers-count')).toHaveText('Liczba klientów: 28');
    await expect(page.locator('[data-customer-id]')).toHaveCount(24);
    expect(csvLines).toHaveLength(29);
    const search = page.getByPlaceholder(/Wyszukaj klienta/i);
    await act(page, () => search.fill('Anna Nowak'));
    const card = page.locator('[data-customer-id]');
    await expect(card).toHaveCount(1);
    await expect(card).toContainText('Anna Nowak');
    const customerId = await card.getAttribute('data-customer-id');
    const filteredPromise = page.waitForEvent('download');
    await act(page, () => exportBtn.click());
    const filtered = await fs.readFile((await (await filteredPromise).path())!, 'utf8');
    expect(filtered.trim().split(/\r?\n/)).toHaveLength(2);
    expect(filtered).toContain('Anna Nowak;');
    await page.goto('/admin/customers?highlight=' + customerId, { waitUntil: 'domcontentloaded' });
    await waitForBlazorReady(page);
    await expect(card).toHaveCount(1);
    await expect(card).toHaveAttribute('data-customer-id', customerId!);
    await page.getByRole('link', { name: 'Pokaż wszystkich klientów' }).click();
    await expect(page.getByTestId('customers-context')).toBeHidden();
    await expect(card).toHaveCount(24);
  });

  test('discount-codes-create-edit-and-confirm-delete', async ({ page }) => {
    await page.goto('/admin/discount-codes', { waitUntil: 'domcontentloaded' });
    await waitForBlazorReady(page);

    const addBtn = page.getByTestId('discount-add-btn');
    await expect(addBtn).toBeVisible({ timeout: 15_000 });
    await act(page, () => addBtn.click());

    const dialog = page.locator('.mud-dialog').first();
    await expect(dialog).toBeVisible({ timeout: 10_000 });

    const codeInput = dialog.getByLabel(/Kod \(UPPERCASE\)/i);
    await codeInput.fill('zima2026');
    const descInput = dialog.getByLabel(/Opis/i);
    await descInput.fill('Promocja zimowa E2E');
    await settle(page).catch(() => {});

    const saveBtn = dialog.getByTestId('discount-dialog-save');
    await act(page, () => saveBtn.click());
    await expect(dialog).toBeHidden({ timeout: 10_000 });

    const table = page.getByTestId('discount-codes-table');
    await expect(table).toBeVisible({ timeout: 10_000 });
    await expect(table.getByText('ZIMA2026')).toBeVisible();
    await expect(table.getByText('Promocja zimowa E2E')).toBeVisible();

    const deleteBtn = page.getByTestId('discount-delete-ZIMA2026');
    await expect(deleteBtn).toBeVisible();
    await act(page, () => deleteBtn.click());

    const confirmAccept = page.getByTestId('confirm-dialog-accept');
    await expect(confirmAccept).toBeVisible({ timeout: 10_000 });
    await act(page, () => confirmAccept.click());

    await expect(page.getByText('ZIMA2026')).toBeHidden({ timeout: 10_000 });
  });

  test('vouchers-generate-and-confirm-cancel', async ({ page }) => {
    await page.goto('/admin/vouchers', { waitUntil: 'domcontentloaded' });
    await waitForBlazorReady(page);

    const addBtn = page.getByTestId('voucher-add-btn');
    await expect(addBtn).toBeVisible({ timeout: 15_000 });
    await act(page, () => addBtn.click());

    const dialog = page.locator('.mud-dialog').first();
    await expect(dialog).toBeVisible({ timeout: 10_000 });

    const recipientInput = dialog.getByLabel(/Dla kogo/i);
    await recipientInput.fill('Katarzyna Testowa');
    await settle(page).catch(() => {});

    const generateBtn = dialog.getByTestId('voucher-dialog-generate');
    await act(page, () => generateBtn.click());

    const createdCodeLocator = dialog.getByTestId('voucher-created-code');
    await expect(createdCodeLocator).toBeVisible({ timeout: 10_000 });
    const voucherCode = (await createdCodeLocator.innerText()).trim();
    expect(voucherCode).toMatch(/^VCH-[A-Z0-9]{4}-[A-Z0-9]{4}-[A-Z0-9]{4}-[A-Z0-9]{4}$/);

    const okBtn = dialog.getByTestId('voucher-dialog-ok');
    await act(page, () => okBtn.click());
    await expect(dialog).toBeHidden({ timeout: 10_000 });

    const table = page.getByTestId('vouchers-table');
    await expect(table).toBeVisible({ timeout: 10_000 });
    await expect(table.getByText(voucherCode)).toBeVisible();

    const cancelBtn = page.getByTestId(`voucher-cancel-${voucherCode}`);
    await expect(cancelBtn).toBeVisible();
    await act(page, () => cancelBtn.click());

    const confirmAccept = page.getByTestId('confirm-dialog-accept');
    await expect(confirmAccept).toBeVisible({ timeout: 10_000 });
    await act(page, () => confirmAccept.click());

    await expect(table.locator('tr', { hasText: voucherCode }).getByText('anulowany')).toBeVisible({ timeout: 10_000 });
  });

  test('pricing-rules-create-and-confirm-delete', async ({ page }) => {
    await page.goto('/admin/pricing', { waitUntil: 'domcontentloaded' });
    await waitForBlazorReady(page);

    const addBtn = page.getByTestId('price-rule-add-btn');
    await expect(addBtn).toBeVisible({ timeout: 15_000 });
    await act(page, () => addBtn.click());

    const dialog = page.locator('.mud-dialog').first();
    await expect(dialog).toBeVisible({ timeout: 10_000 });

    const nameInput = dialog.getByTestId('price-rule-name-input');
    await nameInput.fill('Weekend Majowy E2E');
    await settle(page).catch(() => {});

    const saveBtn = dialog.getByTestId('price-rule-dialog-save');
    await act(page, () => saveBtn.click());
    await expect(dialog).toBeHidden({ timeout: 10_000 });

    const table = page.getByTestId('price-rules-table');
    await expect(table).toBeVisible({ timeout: 10_000 });
    const ruleRow = table.locator('tr', { hasText: 'Weekend Majowy E2E' });
    await expect(ruleRow).toBeVisible();

    const deleteBtn = ruleRow.getByRole('button', { name: /Usuń regułę/i });
    await expect(deleteBtn).toBeVisible();
    await act(page, () => deleteBtn.click());

    const confirmAccept = page.getByTestId('confirm-dialog-accept');
    await expect(confirmAccept).toBeVisible({ timeout: 10_000 });
    await act(page, () => confirmAccept.click());

    await expect(page.getByText('Weekend Majowy E2E')).toBeHidden({ timeout: 10_000 });
  });
});

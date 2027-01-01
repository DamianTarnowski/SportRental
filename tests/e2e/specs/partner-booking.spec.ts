import AxeBuilder from '@axe-core/playwright';
import type { Locator, Page } from '@playwright/test';
import { test, expect, act, settle } from '../kombajn-fixture.mjs';
import { setDarkMode, signInAsDemo, waitForBlazorReady } from '../helpers/demo';
import { queryOracleJson, queryOracleScalar } from '../helpers/kombajn-oracle';

async function enter(page: Page, field: Locator, text: string) {
  await field.fill(text);
  await act(page, () => field.press('Tab'));
}

async function pick(page: Page, field: Locator, text: string) {
  await field.click();
  await field.fill(text);
  const option = page.locator('.mud-popover-open .mud-list-item').filter({ hasText: text });
  await expect(option).toHaveCount(1);
  await act(page, () => option.click());
}

async function demoId(page: Page) {
  const title = page.locator('.rs-dash-hero h1');
  const pattern = /^Demo Wypożyczalnia \[[A-F0-9]{8}\]$/;
  await expect(title).toHaveText(pattern);
  const name = (await title.innerText()).trim();
  expect(name).toMatch(pattern);
  const id = await queryOracleScalar(
    `SELECT "Id" FROM "Tenants" WHERE "IsDemo" AND "Name" = '${name}'`,
  );
  expect(id).toMatch(/^[a-f0-9-]{36}$/);
  return id;
}

function readBikeRental(tenantId: string) {
  return queryOracleJson<{
    Id: string; LineId: string; Source: number; HoursRented: number; Quantity: number; PricePerHour: number;
    PricePerDay: number; Subtotal: number; TotalAmount: number; Seconds: number;
  }>(`
    SELECT r."Id", i."Id" AS "LineId", r."Source", r."HoursRented", i."Quantity", i."PricePerHour", i."PricePerDay",
           i."Subtotal", r."TotalAmount", EXTRACT(EPOCH FROM r."EndDateUtc" - r."StartDateUtc") AS "Seconds"
    FROM "Rentals" r JOIN "RentalItems" i ON i."RentalId" = r."Id"
    JOIN "Products" p ON p."Id" = i."ProductId" AND p."TenantId" = r."TenantId"
    WHERE r."TenantId" = '${tenantId}' AND r."RentalType" = 1 AND p."Sku" = 'BIKE-MTB-001'`);
}

test.describe('Panel wypożyczalni', () => {
  test('wynajem godzinowy z pulpitu zachowuje stawkę i cenę uzgodnioną z klientem', async ({ page }) => {
    test.setTimeout(120_000);
    await signInAsDemo(page);
    const tenantId = await demoId(page);
    await page.getByRole('link', { name: 'Nowy wynajem' }).click();
    await waitForBlazorReady(page);
    const dialog = page.locator('.mud-dialog').filter({ hasText: 'Nowy wynajem' });
    await expect(dialog).toBeVisible();
    await expect(page).toHaveURL(/\/admin\/rentals$/);
    await pick(page, dialog.getByLabel('Wybierz klienta'), 'Anna Nowak');

    // Beyond all pre-existing demo reservations. Enter the return date first.
    const now = Date.now();
    const dateIn = (days: number) => new Date(now + days * 86_400_000)
      .toLocaleDateString('pl-PL', { timeZone: 'Europe/Warsaw', day: '2-digit', month: '2-digit', year: 'numeric' });
    await enter(page, dialog.getByLabel('Data zakończenia'), dateIn(36));
    await enter(page, dialog.getByLabel('Data rozpoczęcia'), dateIn(35));
    await dialog.locator('.mud-input-control.mud-select').filter({ hasText: 'Typ wynajmu' }).click();
    await act(page, () => page.locator('.mud-popover-open .mud-list-item').filter({ hasText: 'Godzinowy' }).click());
    await expect(dialog.getByLabel('Data zakończenia')).toHaveValue(dateIn(35));
    await enter(page, dialog.getByLabel('Godzina do'), '12:00');
    await expect(dialog).toContainText('Rozliczenie za 3 godz.');

    const product = dialog.getByLabel('Wyszukaj produkt');
    const add = dialog.getByRole('button', { name: 'Dodaj', exact: true }).first();
    await pick(page, product, 'HELM-SKI-001');
    await expect(add).toBeDisabled();
    await expect(dialog).toContainText('Ten sprzęt nie ma ceny godzinowej');
    await pick(page, product, 'BIKE-MTB-001');
    await act(page, () => add.click());
    const row = dialog.getByRole('row').filter({ hasText: 'Rower MTB Trek Marlin 6' });
    await expect(row).toContainText('60,00 zł');
    await enter(page, row.getByLabel('Liczba sztuk'), '2');
    await expect(row).toContainText('120,00 zł');
    await enter(page, row.getByLabel('Cena za godzinę'), '17');
    await expect(row).toContainText('102,00 zł');
    await enter(page, dialog.getByLabel('Cena indywidualna'), '95');
    await expect(dialog).toContainText('95,00 zł');
    const viewport = page.viewportSize()!;
    for (const width of [viewport.width, 320]) {
      await page.setViewportSize({ width, height: 900 });
      await settle(page);
      await expect(dialog.getByLabel('Cena indywidualna')).toBeVisible();
      await expect(dialog.getByTestId('rental-form-total')).toContainText('95,00 zł');
      await expect(dialog.getByTestId('rental-form-total')).toBeInViewport({ ratio: 1 });
      const clipped = await dialog.locator(
        '.mud-dialog-content, .mud-dialog-actions, .mud-table-container, .mud-grid, .rs-rate-summary',
      ).evaluateAll(nodes => nodes.filter(node => node.scrollWidth > node.clientWidth + 1)
        .map(node => [node.className, node.clientWidth, node.scrollWidth]));
      expect(clipped, `Pola formularza wychodzą poza ekran przy ${width} px`).toEqual([]);
      const axe = await new AxeBuilder({ page }).include('.mud-dialog')
        .withTags(['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa']).analyze();
      expect(axe.violations.map(v => [v.id, v.nodes.map(n => n.target)])).toEqual([]);
    }
    await page.setViewportSize(viewport);
    await settle(page);
    await act(page, () => dialog.getByRole('button', { name: 'Utwórz wynajem' }).click());
    await expect(dialog).toBeHidden();

    const saved = await readBikeRental(tenantId);
    expect(saved).toEqual([{
      Id: expect.any(String), LineId: expect.any(String), Source: 1, HoursRented: 3, Seconds: 10800, Quantity: 2,
      PricePerHour: 17, PricePerDay: 80, Subtotal: 102, TotalAmount: 95,
    }]);

    await page.reload({ waitUntil: 'domcontentloaded' });
    await waitForBlazorReady(page);
    await expect(dialog).toBeHidden();
    const card = page.locator('.mud-card').filter({ hasText: 'Anna Nowak' }).filter({ hasText: 'Rower MTB Trek Marlin 6' });
    await act(page, () => card.getByRole('button', { name: 'Edytuj', exact: true }).click());
    const edit = page.locator('.mud-dialog').filter({ hasText: 'Edytuj wynajem' });
    await expect(edit).toContainText('95,00 zł');
    await expect(edit.getByLabel('Cena za godzinę')).toHaveValue(/^17[,.]00$/);
    await expect(edit.getByLabel('Cena indywidualna')).toHaveValue(/^95[,.]00$/);
    await act(page, () => edit.getByRole('button', { name: 'Zapisz zmiany' }).click());
    await expect(edit).toBeHidden();
    await settle(page);
    expect(await readBikeRental(tenantId)).toEqual(saved);
  });

  test('wyszukiwanie po telefonie i dodanie sprzętu po kodzie działają poza pierwszą stroną', async ({ page }) => {
    await signInAsDemo(page);
    const shop = await demoId(page);
    const contacts = await queryOracleJson<{ FullName: string; PhoneNumber: string }>(`
      SELECT "FullName", "PhoneNumber" FROM "Customers"
      WHERE "TenantId" = '${shop}' AND "PhoneNumber" IS NOT NULL AND "PhoneNumber" <> ''
      ORDER BY "FullName" DESC, "Id" DESC LIMIT 1`);
    expect(contacts).toHaveLength(1);
    const customer = contacts[0];
    const count = await queryOracleScalar(`SELECT count(*) FROM "Customers" WHERE "TenantId" = '${shop}'`);
    expect(Number(count)).toBeGreaterThan(10);
    await page.getByRole('link', { name: 'Nowy wynajem' }).click();
    await waitForBlazorReady(page);
    const dialog = page.locator('.mud-dialog').filter({ hasText: 'Nowy wynajem' });
    const field = dialog.getByLabel('Wybierz klienta');
    await field.fill(customer.PhoneNumber);
    const person = page.locator('.mud-popover-open .mud-list-item').filter({ hasText: customer.FullName });
    await expect(person).toHaveCount(1);
    await act(page, () => person.click());
    await expect(field).toHaveValue(customer.FullName);

    const now = Date.now();
    const dateIn = (days: number) => new Date(now + days * 86_400_000)
      .toLocaleDateString('pl-PL', { timeZone: 'Europe/Warsaw', day: '2-digit', month: '2-digit', year: 'numeric' });
    await enter(page, dialog.getByLabel('Data zakończenia'), dateIn(36));
    await enter(page, dialog.getByLabel('Data rozpoczęcia'), dateIn(35));
    const sku = dialog.getByLabel('SKU lub kod kreskowy');
    await sku.fill('bike-mtb-001');
    await act(page, () => sku.press('Enter'));
    await expect(sku).toHaveValue('');
    const bike = dialog.getByRole('row').filter({ hasText: 'Rower MTB Trek Marlin 6' });
    await expect(bike).toHaveCount(1);
    await expect(bike.getByLabel('Liczba sztuk')).toHaveValue('1');
    await expect(dialog.getByRole('button', { name: 'Utwórz wynajem' })).toBeEnabled();

    // Two physical keyboard scanners can send the next code before the
    // previous stock lookup returns. Both entries must survive.
    await act(page, async () => {
      await sku.fill('SKI-AM-001');
      await sku.press('Enter');
      await sku.fill('HELM-SKI-001');
      await sku.press('Enter');
    });
    await expect(dialog.getByRole('row').filter({ hasText: 'Narty all-mountain Atomic Vantage 90' })).toHaveCount(1);
    await expect(dialog.getByLabel('Liczba sztuk')).toHaveCount(3);
    await expect(sku).toHaveValue('');
    await act(page, () => dialog.getByRole('button', { name: 'Anuluj', exact: true }).click());
    await expect(dialog).toBeHidden();
    await act(page, () => page.getByRole('button', { name: 'Nowy wynajem', exact: true }).first().click());
    await expect(dialog).toBeVisible();
    await expect(field).toHaveValue('');
    await expect(bike).toHaveCount(0);
    expect(await queryOracleScalar(`SELECT count(*) FROM "Rentals" WHERE "TenantId" = '${shop}'`)).toBe('20');
  });

  test('lista pokazuje następny krok, a dokumenty i etapy można otworzyć klawiaturą', async ({ page }) => {
    await signInAsDemo(page);
    await page.setViewportSize({ width: 1440, height: 970 });
    await page.goto('/admin/rentals', { waitUntil: 'domcontentloaded' });
    await waitForBlazorReady(page);
    const cards = page.locator('[data-rental-id]');
    await expect(cards).toHaveCount(20);
    await expect(cards.nth(2)).toBeInViewport({ ratio: 1 });
    const pickup = cards.filter({ has: page.getByRole('link', { name: 'Wydaj sprzęt' }) }).first();
    const id = await pickup.getAttribute('data-rental-id');
    expect(id).toMatch(/^[a-f0-9-]{36}$/);
    const current = page.locator(`[data-rental-id="${id}"]`);
    await expect(current.getByRole('link', { name: 'Wydaj sprzęt' }))
      .toHaveAttribute('href', `/admin/equipment-handling?rentalId=${id}&action=issue`);
    await expect(current.locator('time')).toHaveCount(2);
    await expect(current.locator('.order-state')).toHaveText('Oczekuje wydania');
    const toggle = current.locator('button[aria-controls^=rental-info-]');
    await expect(toggle).toHaveAttribute('aria-expanded', 'false');
    await expect(page.getByRole('list', { name: 'Etapy wynajmu' })).toHaveCount(0);
    await act(page, () => toggle.press('Enter'));
    await expect(toggle).toHaveAttribute('aria-expanded', 'true');
    const stages = current.getByRole('list', { name: 'Etapy wynajmu' });
    await expect(stages.getByRole('listitem')).toHaveCount(5);
    await expect(stages.locator('[aria-current=step]')).toContainText('Wydanie');
    await expect(current.getByRole('button', { name: 'Wystaw fakturę VAT' })).toBeVisible();
    await expect(current.getByRole('link', { name: 'Otwórz umowę PDF' }))
      .toHaveAttribute('href', `/api/contracts/${id}`);

    for (const width of [1440, 320]) {
      await page.setViewportSize({ width, height: 970 });
      await settle(page);
      await expect(stages).toBeVisible();
      const toolHeights = await current.locator('.secondary-tools button')
        .evaluateAll(buttons => buttons.map(button => button.getBoundingClientRect().height));
      expect(toolHeights.length).toBeGreaterThanOrEqual(2);
      expect(Math.max(...toolHeights)).toBeLessThanOrEqual(48);
      await expect(current.getByRole('button', { name: 'Wyślij SMS' })).toBeVisible();
      const clipped = await current.locator('.order-grid, .order-details, .document-tools, .rs-stage-bar, .register-tools')
        .evaluateAll(nodes => nodes.filter(n => n.scrollWidth > n.clientWidth + 1).map(n => n.className));
      expect(clipped).toEqual([]);
      const audit = await new AxeBuilder({ page }).include(`[data-rental-id="${id}"]`)
        .withTags(['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa']).analyze();
      expect(audit.violations.map(v => [v.id, v.nodes.map(n => n.target)])).toEqual([]);
    }

    await act(page, () => toggle.press('Space'));
    await expect(toggle).toHaveAttribute('aria-expanded', 'false');
    await expect(stages).toBeHidden();
    const returns = cards.filter({ has: page.getByRole('link', { name: 'Przyjmij zwrot' }) });
    await expect(returns).toHaveCount(4);
    await expect(returns.first().getByTestId('return-reminder-action')).toBeVisible();
    await act(page, () => page.getByRole('button', { name: 'Zakończone', exact: true }).click());
    await expect(cards).toHaveCount(12);
    await expect(page.getByRole('button', { name: 'Zakończone', exact: true })).toHaveAttribute('aria-pressed', 'false');
  });

  test('historia wydań i zwrotów zachowuje filtr i otwiera tę samą rezerwację na telefonie', async ({ page }) => {
    await signInAsDemo(page);
    const tenantId = await demoId(page);
    const active = await queryOracleJson<{ Id: string }>(
      `SELECT "Id" FROM "Rentals" WHERE "TenantId" = '${tenantId}' AND "IssuedAtUtc" IS NOT NULL
       AND "ReturnedAtUtc" IS NULL ORDER BY "EndDateUtc", "Id"`,
    );
    expect(active).toHaveLength(4);
    const id = active[0].Id;
    await page.goto('/admin/equipment-handling?action=return', { waitUntil: 'domcontentloaded' });
    await waitForBlazorReady(page);
    const equipment = page.locator('[data-handling-id]');
    await expect(equipment).toHaveCount(4);
    await expect(equipment.first()).toHaveAttribute('data-handling-id', id);

    const search = page.getByLabel('Szukaj w wydaniach i zwrotach');
    await act(page, () => search.fill('#' + id.slice(0, 8)));
    await expect(equipment).toHaveCount(1);
    await expect(equipment).toHaveAttribute('data-handling-id', id);
    await act(page, () => page.getByRole('tab', { name: /Historia/ }).click());
    await expect(page).toHaveURL(/[?&]action=history/);
    const rows = page.locator('[data-history-id]');
    await expect(rows).toHaveCount(1);
    await expect(rows).toHaveAttribute('data-history-id', id);
    await act(page, () => page.getByRole('button', { name: 'Rozwiń pozycje' }).click());
    await expect(page.locator('.history-equipment')).toBeVisible();

    await page.setViewportSize({ width: 320, height: 800 });
    await page.goto(`/admin/equipment-handling?action=history&rentalId=${id}`, { waitUntil: 'domcontentloaded' });
    await waitForBlazorReady(page);
    await expect(page.getByTestId('handling-context-filter')).toContainText('#' + id.slice(0, 8).toUpperCase());
    await expect(rows).toHaveCount(1);
    await expect(rows).toHaveAttribute('data-history-id', id);
    await rows.locator('summary').press('Enter');
    await expect(rows.locator('.history-equipment')).toBeVisible();
    expect(await page.evaluate(() => document.documentElement.scrollWidth <= document.documentElement.clientWidth)).toBe(true);
    await rows.getByRole('link', { name: 'Otwórz wynajem', exact: false }).click();
    await waitForBlazorReady(page);
    await expect(page.locator('[data-rental-id]')).toHaveAttribute('data-rental-id', id);
    await expect(page.getByRole('list', { name: 'Etapy wynajmu' })).toBeVisible();
  });

  test('obsługa przyjmuje zapłatę przy wydaniu i może od razu wydać sprzęt', async ({ page }) => {
    await signInAsDemo(page);
    const shop = await demoId(page);
    const [{ Id: id, TotalAmount: price }] = await queryOracleJson<{ Id: string; TotalAmount: number }>(`
      SELECT "Id", "TotalAmount" FROM "Rentals"
      WHERE "TenantId" = '${shop}' AND "Status" = 1 AND "PaidAmount" = 0 AND "IssuedAtUtc" IS NULL
      ORDER BY "StartDateUtc", "Id"`);
    await page.setViewportSize({ width: 320, height: 800 });
    const pickup = `/admin/equipment-handling?rentalId=${id}&action=issue`;
    await page.goto(pickup, { waitUntil: 'domcontentloaded' });
    await waitForBlazorReady(page);
    const card = page.locator(`[data-handling-id="${id}"]`);
    await expect(card).toContainText('Brak płatności za wynajem');
    await expect(card.getByRole('button', { name: 'Wydaj sprzęt' })).toHaveCount(0);
    expect(await page.evaluate(() => document.documentElement.scrollWidth <= document.documentElement.clientWidth)).toBe(true);
    await act(page, () => card.getByTestId('collect-at-pickup').click());
    const dialog = page.locator('.mud-dialog');
    await act(page, () => dialog.getByText('Karta (terminal)').click());
    await act(page, () => dialog.getByRole('button', { name: 'Zatwierdź płatność' }).click());
    await expect(dialog).toBeHidden();
    await expect(card.getByTestId('collect-at-pickup')).toHaveCount(0);
    expect(await queryOracleJson(`
      SELECT "Status", "PaidAmount", "PaymentMethod", (SELECT count(*) FROM "AuditLogs" WHERE "TenantId" = '${shop}'
        AND "EntityId" = '${id}' AND "Action" = 'PaymentMarkedPaid') AS "Logged"
      FROM "Rentals" WHERE "Id" = '${id}'`)).toEqual([{ Status: 2, PaidAmount: price, PaymentMethod: 'Card', Logged: 1 }]);

    // Rezerwacje z bazy demonstracyjnej nie mają jeszcze umowy. Z tej samej karty da się do niej dojść.
    await expect(card).toContainText('wygeneruj umowę przed wydaniem');
    await card.getByRole('link', { name: 'Otwórz wynajem' }).click();
    await waitForBlazorReady(page);
    const rental = page.locator(`[data-rental-id="${id}"]`);
    const [contract] = await Promise.all([
      page.waitForEvent('popup'),
      act(page, () => rental.getByRole('button', { name: 'Wygeneruj umowę' }).click()),
    ]);
    await contract.close();
    await page.goto(pickup, { waitUntil: 'domcontentloaded' });
    await waitForBlazorReady(page);
    await expect(card.getByRole('button', { name: 'Wydaj sprzęt' })).toBeEnabled();
  });

  test('rozliczenie szkody zachowuje opłatę za wynajem i cofa wyłącznie dopłatę', async ({ page }) => {
    await signInAsDemo(page);
    const shop = await demoId(page);
    const issued = await queryOracleJson<{ Id: string; PaidAmount: number; TotalAmount: number }>(`
      SELECT "Id", "PaidAmount", "TotalAmount" FROM "Rentals"
      WHERE "TenantId" = '${shop}' AND "Status" = 3 AND "IssuedAtUtc" IS NOT NULL AND "ReturnedAtUtc" IS NULL
      ORDER BY "EndDateUtc", "Id"`);
    expect(issued).toHaveLength(4);
    const { Id: id, PaidAmount: fee, TotalAmount: price } = issued[0];
    expect(id).toMatch(/^[a-f0-9-]{36}$/);
    expect(fee).toBeGreaterThan(0);
    expect(fee).toBe(price);

    await page.goto(`/admin/equipment-handling?action=return&rentalId=${id}`, { waitUntil: 'domcontentloaded' });
    await waitForBlazorReady(page);
    await act(page, () => page.locator(`[data-handling-id="${id}"]`).getByRole('button', { name: /Przyjmij zwrot/ }).click());
    const dialog = page.locator('.mud-dialog');
    await enter(page, dialog.getByLabel('Za uszkodzenia'), '45');
    await expect(dialog.getByTestId('damage-summary')).toContainText('Dopłata za szkodę 45,00 zł');
    await act(page, () => dialog.locator('.mud-chip').filter({ hasText: /^Drobne$/ }).click());
    await act(page, () => dialog.getByRole('button', { name: 'Potwierdź' }).click());
    await expect(dialog).toBeHidden();

    await page.goto(`/admin/rentals?focus=${id}`, { waitUntil: 'domcontentloaded' });
    await waitForBlazorReady(page);
    const link = page.locator(`[data-rental-id="${id}"]`).getByRole('link', { name: 'Rozlicz szkodę' });
    await expect(link).toHaveAttribute('href', `/admin/payments?focus=${id}`);
    await link.click();
    await waitForBlazorReady(page);
    const filter = page.getByTestId('filter-damages');
    await expect(filter).toHaveText('Dopłaty za szkody · 1');
    await act(page, () => filter.click());
    await expect(page.getByTestId('damage-amount')).toContainText('Szkoda 45,00 zł');
    await act(page, () => page.getByTestId('collect-damage').click());
    await expect(dialog).toContainText('Dopłata za uszkodzenia');
    await expect(dialog).toContainText('45,00 zł');
    await act(page, () => dialog.getByText('Karta (terminal)').click());
    await act(page, () => dialog.getByRole('button', { name: 'Zatwierdź płatność' }).click());
    await expect(dialog).toBeHidden();
    await expect(filter).toHaveText('Dopłaty za szkody · 0');

    const readBalance = () => queryOracleJson<{
      Status: number; PaidAmount: number; TotalAmount: number; DamageCharge: number;
      DepositAppliedToDamage: number; Damage: number | null; Method: string | null; Logged: number;
    }>(`
      SELECT "Status", "PaidAmount", "TotalAmount", "DamageCharge", "DepositAppliedToDamage",
             "DamagePayment_Amount" AS "Damage", "DamagePayment_Method" AS "Method",
             (SELECT count(*) FROM "AuditLogs" WHERE "TenantId" = '${shop}' AND "EntityId" = '${id}'
              AND "Action" IN ('DamagePaymentRecorded', 'DamagePaymentReversed')) AS "Logged"
      FROM "Rentals" WHERE "TenantId" = '${shop}' AND "Id" = '${id}'`);
    const stable = { Status: 4, TotalAmount: price, PaidAmount: fee, DamageCharge: 45, DepositAppliedToDamage: 0 };
    expect(await readBalance()).toEqual([{ ...stable, Damage: 45, Method: 'Card', Logged: 1 }]);

    await page.setViewportSize({ width: 390, height: 844 });
    await page.reload({ waitUntil: 'domcontentloaded' });
    await waitForBlazorReady(page);
    await expect(page.getByTestId('payment-focus')).toContainText('#' + id.slice(0, 8).toUpperCase());
    await expect(page.getByTestId('payment-focus').getByRole('link', { name: 'Pokaż wszystkie płatności' }))
      .toHaveAttribute('href', '/admin/payments');
    await expect(page.getByTestId('damage-receipt')).toContainText('Dopłacono 45,00 zł · Karta');
    await expect(page.getByTestId('collect-damage')).toHaveCount(0);
    const audit = await new AxeBuilder({ page })
      .withTags(['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa']).analyze();
    expect(audit.violations.map(issue => [issue.id, issue.nodes.map(node => node.target)])).toEqual([]);
    for (const width of [390, 320]) {
      await page.setViewportSize({ width, height: 844 });
      await settle(page);
      expect(await page.evaluate(() => document.documentElement.scrollWidth <= document.documentElement.clientWidth)).toBe(true);
      const charge = await page.getByTestId('damage-amount').boundingBox();
      const payment = await page.getByTestId('damage-receipt').boundingBox();
      expect(payment!.y).toBeGreaterThanOrEqual(charge!.y + charge!.height - 1);
      expect(payment!.width).toBeGreaterThan(100);
      await expect(page.getByTestId('reverse-damage')).toBeVisible();
    }
    await act(page, () => page.getByTestId('reverse-damage').click());
    await expect(dialog).toContainText('45,00 zł');
    await act(page, () => dialog.getByTestId('confirm-dialog-accept').click());
    await expect(dialog).toBeHidden();
    await expect(page.getByTestId('collect-damage')).toBeVisible();
    await expect(filter).toHaveText('Dopłaty za szkody · 1');
    expect(await readBalance()).toEqual([{ ...stable, Damage: null, Method: null, Logged: 2 }]);
  });

  test('właściciel wybiera tryb asystenta i może cofnąć zmianę limitów', async ({ page }) => {
    await signInAsDemo(page);
    const shop = await demoId(page);
    const state = () => queryOracleJson<{ Mode: number; Daily: number | null; Monthly: number | null; Changes: number }>(`
      SELECT "AiWriteMode" AS "Mode", "AiDailyBudgetUsd" AS "Daily", "AiMonthlyBudgetUsd" AS "Monthly",
        (SELECT count(*) FROM "AuditLogs" WHERE "TenantId" = '${shop}' AND "EntityId" = '${shop}'
         AND "Action" IN ('AiGovernance.Updated', 'AiGovernance.Restored')) AS "Changes"
      FROM "Tenants" WHERE "Id" = '${shop}'`);
    const original = (await state())[0];
    expect(original.Mode).toBe(0);
    await page.goto('/admin/ai-settings', { waitUntil: 'domcontentloaded' });
    await waitForBlazorReady(page);
    const save = page.getByTestId('save-tenant-ai-governance');
    const active = page.getByTestId('ai-active-mode');
    const daily = page.getByTestId('ai-daily-limit');
    const monthly = page.getByTestId('ai-monthly-limit');
    const undo = page.getByTestId('undo-tenant-ai-governance');
    await expect(active).toHaveText('Propozycje');
    await expect(page.getByTestId('ai-suggest')).toBeChecked();
    await expect(save).toBeDisabled();
    await act(page, () => page.getByTestId('ai-auto').check());
    await act(page, () => daily.fill('0,0150'));
    await act(page, () => monthly.fill('0,01'));
    await expect(page.getByTestId('ai-limit-error')).toContainText('niższy');
    await expect(save).toBeDisabled();
    expect((await state())[0]).toEqual(original);

    await act(page, () => monthly.fill('5.50'));
    await expect(active).toHaveText('Propozycje');
    await expect(save).toBeEnabled();
    await act(page, () => save.click());
    await expect(active).toHaveText('Automatyczny');
    await expect(daily).toHaveValue('0,015');
    expect((await state())[0]).toEqual({ Mode: 1, Daily: 0.015, Monthly: 5.5, Changes: original.Changes + 1 });

    await page.setViewportSize({ width: 320, height: 800 });
    await settle(page);
    await expect(undo).toBeVisible();
    // A temporary drawer must not animate the old 248px desktop margin through the form.
    const inset = await page.locator('#main-content').evaluate(el => getComputedStyle(el).marginInlineStart);
    expect(inset).toBe('0px');
    expect(await page.evaluate(() => document.documentElement.scrollWidth <= document.documentElement.clientWidth)).toBe(true);
    await act(page, () => undo.click());
    await expect(undo).toHaveCount(0);
    await expect(active).toHaveText('Propozycje');
    expect((await state())[0]).toEqual({ ...original, Changes: original.Changes + 2 });
    await page.reload({ waitUntil: 'domcontentloaded' });
    await waitForBlazorReady(page);
    await expect(page.getByTestId('ai-suggest')).toBeChecked();
    await expect(save).toBeDisabled();
  });

  test('alerty na pulpicie i numer w płatnościach prowadzą do właściwych wynajmów', async ({ page }) => {
    await signInAsDemo(page);
    const tenantId = await demoId(page);
    const pending = await queryOracleJson<{ Id: string }>(
      `SELECT "Id" FROM "Rentals" WHERE "TenantId" = '${tenantId}' AND "Status" = 1 ORDER BY "Id"`,
    );
    expect(pending).toHaveLength(3);

    const unpaid = page.getByRole('link', { name: /Brak płatności/ });
    await expect(unpaid).toContainText('3');
    await unpaid.click();
    await waitForBlazorReady(page);
    const cards = page.locator('[data-rental-id]');
    await expect(page.getByTestId('rentals-context')).toContainText('Nieopłacone wynajmy');
    await expect(cards).toHaveCount(3);
    const ids = await cards.evaluateAll(nodes => nodes.map(n => n.getAttribute('data-rental-id')).sort());
    expect(ids).toEqual(pending.map(r => r.Id));

    const search = page.getByLabel('Wyszukaj wynajem');
    await act(page, () => search.fill('#' + ids[0]!.slice(0, 8).toUpperCase()));
    await expect(cards).toHaveCount(1);
    await expect(cards).toHaveAttribute('data-rental-id', ids[0]!);
    await act(page, () => search.fill(''));
    await expect(cards).toHaveCount(3);

    await page.getByRole('link', { name: 'Pokaż wszystkie wynajmy' }).click();
    await expect(page.getByTestId('rentals-context')).toBeHidden();
    await expect(cards).toHaveCount(20);

    await page.goto('/admin/payments', { waitUntil: 'domcontentloaded' });
    await waitForBlazorReady(page);
    const link = page.locator('a.rs-pay-link').first();
    await expect(link).toHaveAttribute('href', /^\/admin\/rentals\?focus=[a-f0-9-]{36}$/);
    const id = (await link.getAttribute('href'))!.split('focus=')[1];
    await link.click();
    await waitForBlazorReady(page);
    await expect(cards).toHaveCount(1);
    await expect(cards).toHaveAttribute('data-rental-id', id);
    await expect(page.getByTestId('rentals-context')).toContainText('#' + id.slice(0, 8).toUpperCase());

    await page.setViewportSize({ width: 390, height: 844 });
    await page.goto('/admin/rentals?highlight=' + pending[1].Id, { waitUntil: 'domcontentloaded' });
    await waitForBlazorReady(page);
    await expect(cards).toHaveCount(1);
    await expect(cards).toHaveAttribute('data-rental-id', pending[1].Id);
    await expect(page.getByTestId('rentals-context')).toContainText('#' + pending[1].Id.slice(0, 8).toUpperCase());
  });

  test('obsługa anuluje rezerwację z podanym powodem', async ({ page }) => {
    await signInAsDemo(page);
    const tenantId = await demoId(page);
    const id = await queryOracleScalar(
      `SELECT "Id" FROM "Rentals" WHERE "TenantId" = '${tenantId}' AND "Status" = 1 ORDER BY "Id" LIMIT 1`,
    );
    await page.goto(`/admin/rentals?focus=${id}`, { waitUntil: 'domcontentloaded' });
    await waitForBlazorReady(page);
    const card = page.locator(`[data-rental-id="${id}"]`);
    await act(page, () => card.getByTestId('rental-cancel').click());
    const dialog = page.locator('.mud-dialog').filter({ hasText: 'Anuluj rezerwację' });
    await expect(dialog.getByTestId('rental-cancel-effects')).toContainText('Sprzęt od razu wraca do oferty.');
    await page.setViewportSize({ width: 320, height: 800 });
    await settle(page);
    const audit = await new AxeBuilder({ page }).include('.mud-dialog')
      .withTags(['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa']).analyze();
    expect(audit.violations.map(v => [v.id, v.nodes.map(n => n.target)])).toEqual([]);
    await enter(page, dialog.getByLabel('Powód (opcjonalnie)'), 'sprzęt jest w naprawie');
    await act(page, () => dialog.getByTestId('rental-cancel-confirm').click());
    await expect(dialog).toBeHidden();
    await expect(card.getByTestId('rental-cancel')).toHaveCount(0);

    expect(await queryOracleScalar(`SELECT "Status" FROM "Rentals" WHERE "Id" = '${id}'`)).toBe('5');
    expect(await queryOracleScalar(
      `SELECT COUNT(*) FROM "AuditLogs" WHERE "TenantId" = '${tenantId}' AND "Action" = 'RentalCancelled' AND "Message" LIKE '%sprzęt jest w naprawie'`,
    )).toBe('1');
  });

  test('plan dnia ma osobne odnośniki, mieści się na 320 px i działa w ciemnym motywie', async ({ page }) => {
    test.setTimeout(90_000);
    await signInAsDemo(page);
    const events = page.getByTestId('dashboard-event');
    await expect(events).toHaveCount(4);
    await expect(page.locator('.overview .week li')).toHaveCount(7);
    await expect(page.locator('.overview .ruler')).toHaveCSS('border-top-width', '2px');
    await act(page, () => page.getByRole('button', { name: 'Odśwież pulpit' }).click());
    await expect(events).toHaveCount(4);

    await page.setViewportSize({ width: 320, height: 800 });
    await setDarkMode(page, true);
    await settle(page);
    const layout = await page.locator('.overview').evaluate(root => {
      const blocks = [...root.querySelectorAll('[data-testid="dashboard-event"]')].map(e => e.getBoundingClientRect());
      return {
        hourLabelsFit: [...root.querySelectorAll('.ruler span')].every(e => e.clientHeight < 24),
        separate: blocks.every((rect, i) => i === 0 || rect.top >= blocks[i - 1].bottom),
        extraWidth: document.documentElement.scrollWidth - document.documentElement.clientWidth,
        clipped: [root, ...root.querySelectorAll('.panel, .actions, .rs-kpi-card, .week, .agenda')]
          .filter(e => e.scrollWidth > e.clientWidth + 1).map(e => e.className),
      };
    });
    expect(layout).toEqual({ hourLabelsFit: true, separate: true, extraWidth: 0, clipped: [] });
    const dark = await new AxeBuilder({ page }).include('.overview')
      .withTags(['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa']).analyze();
    expect(dark.violations.map(v => [v.id, v.nodes.map(n => n.target)])).toEqual([]);

    const first = events.first();
    await expect(first).toHaveAttribute('href', /^\/admin\/rentals\?highlight=[a-f0-9-]{36}$/);
    const id = (await first.getAttribute('href'))!.split('highlight=')[1];
    await first.click();
    await waitForBlazorReady(page);
    await expect(page.locator('[data-rental-id]')).toHaveCount(1);
    await expect(page.locator('[data-rental-id]')).toHaveAttribute('data-rental-id', id);
  });

  test('pulpit i magazyn pokazują te same wolne produkty z uwzględnieniem częściowych wydań', async ({ page }) => {
    await signInAsDemo(page);
    const tenantId = await demoId(page);
    const available = page.getByRole('link', { name: /Wolne produkty/ });
    const count = Number(await available.locator('.rs-kpi-value').innerText());
    expect(count).toBeGreaterThan(24);
    await available.click();
    await waitForBlazorReady(page);
    await expect(page.getByTestId('products-free-filter')).toBeVisible();
    await expect(page.getByTestId('partner-products-count')).toHaveText('Liczba produktów: ' + count);
    await expect(page.locator('[data-product-id]')).toHaveCount(24);

    const search = page.getByLabel('Wyszukaj produkt');
    await act(page, () => search.fill('bike-mtb-001'));
    const cards = page.locator('[data-product-id]');
    await expect(cards).toHaveCount(1);
    const stored = await queryOracleJson<{ Id: string; AvailableQuantity: number; HowManyRented: number }>(
      `SELECT "Id", "AvailableQuantity", "HowManyRented" FROM "Products"
       WHERE "TenantId" = '${tenantId}' AND "Sku" = 'BIKE-MTB-001'`,
    );
    expect(stored).toEqual([{ Id: expect.any(String), AvailableQuantity: 4, HowManyRented: 1 }]);
    await expect(cards).toHaveAttribute('data-product-id', stored[0].Id);
    await expect(cards).toContainText('3/4 wolne');
    await act(page, () => search.fill(''));
    await expect(cards).toHaveCount(24);
    await page.getByRole('button', { name: 'Pokaż cały katalog' }).click();
    await expect(page.getByTestId('products-free-filter')).toBeHidden();
    await expect(page).toHaveURL(/\/admin\/products$/);
  });

  test('plan przychodu otwiera składające się na niego kwoty i pozwala wyszukać numer wynajmu', async ({ page }) => {
    await signInAsDemo(page);
    const plan = page.getByRole('link', { name: /Przychód dziś/ });
    const cents = (text: string) => Number(text.replace(/\D/g, ''));
    const expected = cents(await plan.locator('.rs-kpi-value').innerText());
    expect(expected).toBeGreaterThan(0);
    await plan.click();
    await waitForBlazorReady(page);
    await expect(page.getByTestId('payment-window')).toContainText('Wartość umów z odbiorem dzisiaj');

    const amounts = page.getByTestId('payment-contribution');
    await expect(amounts).toHaveCount(2);
    expect((await amounts.allTextContents()).map(cents).reduce((a, b) => a + b, 0)).toEqual(expected);
    const links = page.locator('a.rs-pay-link');
    const number = (await links.first().innerText()).trim();
    expect(number).toMatch(/^#[A-F0-9]{8}$/);
    const search = page.getByLabel(/Szukaj płatności po kliencie/);
    await act(page, () => search.fill(number));
    await expect(links).toHaveCount(1);
    await expect(links).toHaveText(number);
    await page.getByRole('link', { name: 'Pokaż wszystkie płatności' }).click();
    await expect(page.getByTestId('payment-window')).toBeHidden();
    await expect(links).toHaveCount(20);
    await expect(search).toHaveValue('');
  });
});

import AxeBuilder from '@axe-core/playwright';
import { test, expect } from '../kombajn-fixture.mjs';
import { e2eShotPath, waitForCustomerPageReady } from '../helpers/demo';

test.describe('Katalog i terminy', () => {
  test('wyszukiwanie ze strony głównej zachowuje polskie znaki i wybrany termin', async ({ page }) => {
    await page.goto('/home', { waitUntil: 'domcontentloaded' });
    await waitForCustomerPageReady(page);
    await expect(page.locator('.sr-hero-poster')).toBeVisible();
    expect(await page.locator('.sr-hero-poster').evaluate((image: HTMLImageElement) => image.naturalWidth)).toBeGreaterThan(0);
    await page.getByRole('searchbox').fill('Łódź & narty');
    await page.getByRole('button', { name: 'Szukaj', exact: true }).click();
    await page.waitForURL(url => url.pathname === '/products' && url.searchParams.get('search') === 'Łódź & narty');
    await waitForCustomerPageReady(page);
    await expect(page.locator('.products-active-filters')).toContainText('Łódź & narty');
    await page.getByRole('button', { name: 'Weekend', exact: true }).click();
    await expect(page.getByTestId('catalog-current-period')).toContainText('2 dni');
    const saved = new URL(page.url());
    expect(saved.searchParams.get('search')).toBe('Łódź & narty');
    expect(saved.searchParams.has('userLat')).toBeFalsy();
    expect(saved.searchParams.has('userLon')).toBeFalsy();
    await page.reload({ waitUntil: 'domcontentloaded' });
    await waitForCustomerPageReady(page);
    await expect(page.getByTestId('catalog-pickup')).toHaveValue(saved.searchParams.get('pickup')!);
    await expect(page.getByTestId('catalog-return')).toHaveValue(saved.searchParams.get('returnAt')!);
    await page.getByRole('button', { name: 'Usuń termin' }).click();
    await expect(page.getByTestId('catalog-current-period')).toHaveCount(0);
    expect(new URL(page.url()).searchParams.get('search')).toBe('Łódź & narty');
    await page.setViewportSize({ width: 390, height: 844 });
    await expect(page.locator('.products-mobile .period-toggle')).toBeVisible();
    await page.setViewportSize({ width: 1280, height: 900 });
    await expect(page.locator('.products-hero')).toBeVisible();
    await expect(page.locator('.products-active-filters')).toContainText('Łódź & narty');
  });

  test('błędny termin na telefonie o szerokości 320 px można poprawić bez utraty filtrów', async ({ page }) => {
    await page.setViewportSize({ width: 320, height: 780 });
    await page.goto('/products?category=Narty&pickup=2000-01-01T10:00&returnAt=2000-01-02T10:00', {
      waitUntil: 'domcontentloaded',
    });
    await waitForCustomerPageReady(page);
    await expect(page.locator('.products-mobile .period-error')).toContainText('2 minuty');
    await page.getByRole('button', { name: 'Jutro', exact: true }).click();
    await expect(page.getByTestId('catalog-current-period')).toContainText('1 dzień');
    expect(new URL(page.url()).searchParams.get('category')).toBe('Narty');
    await page.locator('.period-toggle').click();
    await expect(page.getByTestId('catalog-return')).toBeVisible();
    await page.getByTestId('catalog-return').fill(await page.getByTestId('catalog-pickup').inputValue());
    await page.getByTestId('catalog-check').click();
    await expect(page.locator('.period-error')).toContainText('po odbiorze');
    await expect(page.getByTestId('catalog-current-period')).toContainText('1 dzień');
    const overflow = await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth);
    expect(overflow).toBeLessThanOrEqual(1);
    const result = await new AxeBuilder({ page }).withTags(['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa']).analyze();
    expect(result.violations.filter(v => v.impact === 'serious' || v.impact === 'critical')).toEqual([]);
    await page.screenshot({ path: e2eShotPath('marketplace/catalog-invalid-320.png'), fullPage: true });
    await page.getByRole('button', { name: 'Usuń termin' }).click();
    await expect(page.locator('.period-error')).toHaveCount(0);
    await expect(page).toHaveURL(/\/products\?category=Narty$/);
  });

  test('katalog ładuje mapę dopiero po jej otwarciu, bez edytora zdjęć i skanera', async ({ page }) => {
    const vendors: string[] = [];
    page.on('request', request => {
      const file = new URL(request.url()).pathname;
      if (file.startsWith('/lib/leaflet/') || file.startsWith('/lib/croppie/') || file.includes('/js/html5-qrcode.')) {
        vendors.push(file);
      }
    });
    await page.goto('/products', { waitUntil: 'load' });
    await waitForCustomerPageReady(page);
    await expect(page.locator('.products-hero')).toBeVisible();
    expect(vendors).toEqual([]);

    await page.locator('.sr-header-nav a[href="map"]').click();
    await waitForCustomerPageReady(page);
    const canvas = page.locator('#rental-map.leaflet-container');
    await expect(canvas.locator('.leaflet-control-zoom-in')).toBeVisible();
    await expect(canvas.locator('.leaflet-tile-loaded').first()).toBeVisible();
    expect(vendors.filter(file => file.endsWith('.js'))).toHaveLength(1);
    expect(vendors.filter(file => file.endsWith('.css'))).toHaveLength(1);
    expect(vendors.every(file => file.startsWith('/lib/leaflet/'))).toBeTruthy();

    await canvas.click({ position: { x: 120, y: 120 } });
    await expect(page.locator('.user-location-marker')).toBeVisible();
    await expect(page.getByText('Lokalizacja ustawiona!', { exact: true })).toBeVisible();
    await page.getByRole('button', { name: 'Wyczyść', exact: true }).click();
    await expect(page.locator('.user-location-marker')).toHaveCount(0);
  });
});

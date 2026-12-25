import AxeBuilder from '@axe-core/playwright';
import { test, expect } from '../kombajn-fixture.mjs';
import { e2eShotPath, waitForCustomerPageReady } from '../helpers/demo';

test.describe('Katalog i terminy', () => {
  test('koszyk i konto pozostają w zasięgu od małego telefonu po szeroki pulpit', async ({ page }) => {
    for (const path of ['/home', '/products']) {
      await page.goto(path, { waitUntil: 'domcontentloaded' });
      await waitForCustomerPageReady(page);
      const header = page.locator('header[data-sr-nav-interactive="true"]');
      await expect(header).toBeVisible();
      await page.evaluate(() => document.fonts.ready);
      for (const width of [320, 375, 390, 767, 768, 860, 960, 1023, 1024, 1180, 1440]) {
        await page.setViewportSize({ width, height: 840 });
        const menu = header.getByRole('button', { name: 'Otwórz menu' });
        if (width < 1024) await expect(menu).toBeVisible();
        else await expect(header.locator('a[href="map"]')).toBeVisible();

        for (const link of path === '/home' ? ['cart', 'login', 'register'] : ['cart', 'login']) {
          const action = header.locator(`a[href="${link}"]`);
          await expect(action, `${path} · ${width}px · ${link}`).toBeInViewport({ ratio: 1 });
          const reachable = await action.evaluate(element => {
            const rect = element.getBoundingClientRect();
            const top = document.elementFromPoint(rect.x + rect.width / 2, rect.y + rect.height / 2);
            return top === element || element.contains(top);
          });
          expect(reachable, `Zasłonięty link ${link} przy ${width}px`).toBe(true);
        }
      }
      await page.setViewportSize({ width: 860, height: 840 });
      await header.getByRole('button', { name: 'Otwórz menu' }).click();
      const drawer = page.locator(path === '/home' ? '#home-mobile-drawer' : '#client-mobile-drawer');
      await expect(drawer.locator('a[href="products"]').first()).toBeVisible();
      await expect(drawer.locator('a[href="map"]').first()).toBeVisible();
    }
  });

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

  test('sortowanie według kosztu terminu mieści się na 320 px i zachowuje szukaną frazę', async ({ page }) => {
    await page.setViewportSize({ width: 320, height: 780 });
    await page.goto('/products', { waitUntil: 'domcontentloaded' });
    await waitForCustomerPageReady(page);
    await page.locator('.products-mobile .period-toggle').click();
    await page.getByRole('button', { name: 'Jutro', exact: true }).click();
    await expect(page.getByTestId('catalog-current-period')).toBeVisible();
    await page.locator('.products-mobile-filter-btn').click();
    const filters = page.locator('#mobile-product-filters');
    const order = filters.getByRole('combobox', { name: 'Sortuj', exact: true });
    await order.selectOption({ label: 'Najtaniej za termin' });
    await expect(page).toHaveURL(/sort=period-asc/);
    await expect(order).toHaveValue('period-asc');
    await expect(order.locator('option:checked')).toHaveText('Najtaniej za termin');
    expect(await page.evaluate(() => document.documentElement.scrollWidth <= document.documentElement.clientWidth)).toBe(true);
    const clipped = await filters.locator('.mobile-filter-row').evaluateAll(rows =>
      rows.some(row => row.scrollWidth > row.clientWidth + 1));
    expect(clipped).toBe(false);
    await filters.locator('input[placeholder="Nazwa sprzętu"]').fill('Narty 165');
    await filters.locator('.catalog-results-button').click();
    await expect(filters).toBeHidden();
    await expect(page.locator('.products-mobile-stats')).toBeFocused();
    expect(new URL(page.url()).searchParams.get('search')).toBe('Narty 165');

    await page.reload({ waitUntil: 'domcontentloaded' });
    await waitForCustomerPageReady(page);
    await page.locator('.products-mobile .period-toggle').click();
    await page.getByRole('button', { name: 'Usuń termin', exact: true }).click();
    await expect(page).toHaveURL(/sort=price-asc/);
    expect(new URL(page.url()).searchParams.get('search')).toBe('Narty 165');
    expect(new URL(page.url()).searchParams.has('pickup')).toBe(false);
    await page.locator('.products-mobile-filter-btn').click();
    await expect(order.locator('option:checked')).toHaveText('Najtaniej za dzień');
    await expect(order.locator('option[value="period-asc"]')).toHaveCount(0);

    if (await page.locator('html').getAttribute('data-theme') !== 'dark')
      await page.locator('.sr-theme-toggle').click();
    await expect(page.locator('html')).toHaveAttribute('data-theme', 'dark');
    await expect(filters.getByRole('button', { name: 'Resetuj filtry' })).toBeVisible();
    const audit = await new AxeBuilder({ page }).include('#mobile-product-filters')
      .withTags(['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa']).analyze();
    expect(audit.violations.map(v => [v.id, v.nodes.map(n => n.target)])).toEqual([]);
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

  test('znaczniki dwóch odległych punktów mieszczą się na mapie, a oferta jest dostępna z klawiatury', async ({ page }) => {
    await page.setViewportSize({ width: 320, height: 730 });
    await page.goto('/map', { waitUntil: 'domcontentloaded' });
    await waitForCustomerPageReady(page);
    const canvas = page.locator('#rental-map.leaflet-container');
    await expect(canvas.locator('.leaflet-tile-loaded').first()).toBeVisible();

    // Exercise the real Leaflet layer and popup adapter with two fixed locations,
    // even on workers whose synthetic catalog starts without published shops.
    const points = [
      { tenantId: '539b2329-77fa-4def-b087-00d32f2213ab', tenantName: 'Przystań nad Bałtykiem', lat: 54.52, lon: 18.53, productCount: 2 },
      { tenantId: '5a9a2826-8a12-482f-b983-05bd44161f79', tenantName: 'Pod stokiem', lat: 49.29, lon: 19.95, productCount: 3 },
    ];
    await page.evaluate(locations => {
      const adapter = (window as any).leafletMap;
      adapter.addShopMarkers('rental-map', locations);
    }, points);
    const markers = canvas.locator('.shop-marker');
    await expect(markers).toHaveCount(2);
    await expect.poll(() => markers.evaluateAll(elements => elements.every(element => {
      const bounds = element.closest('#rental-map')!.getBoundingClientRect();
      const rect = element.getBoundingClientRect();
      return rect.left >= bounds.left && rect.top >= bounds.top &&
        rect.right <= bounds.right && rect.bottom <= bounds.bottom;
    }))).toBe(true);
    await page.evaluate(shop => {
      (window as any).leafletMap.focusShopMarker('rental-map', shop.tenantId, shop.lat, shop.lon, 14);
    }, points[1]);
    const popup = canvas.locator('.leaflet-popup-content');
    await expect(popup).toContainText(points[1].tenantName);
    const offer = popup.getByRole('link', { name: 'Zobacz ofertę' });
    await expect(offer).toBeFocused();
    await expect(offer).toBeInViewport({ ratio: 1 });
    await expect(offer).toHaveAttribute('href', new RegExp('/products\\?tenantId=' + points[1].tenantId + '$'));
    await offer.press('Enter');
    await expect(page).toHaveURL(new RegExp('/products\\?tenantId=' + points[1].tenantId + '$'));
  });
});

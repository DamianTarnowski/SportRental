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
    // Focus must settle before a pointer can land on the action below
    // the fold. A smooth root scroll can move the action during a tap.
    await expect(page.locator('html')).toHaveCSS('scroll-behavior', 'auto');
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
      { tenantId: '539b2329-77fa-4def-b087-00d32f2213ab', tenantName: 'Przystań nad Bałtykiem', lat: 54.52, lon: 18.53, productCount: 2, city: 'Gdynia', badge: '150 zł', ordinal: 1 },
      { tenantId: '5a9a2826-8a12-482f-b983-05bd44161f79', tenantName: 'Pod stokiem', lat: 49.29, lon: 19.95, productCount: 3, city: 'Zakopane', badge: '290 zł', ordinal: 2 },
    ];
    await page.evaluate(locations => {
      const adapter = (window as any).leafletMap;
      adapter.addShopMarkers('rental-map', locations);
    }, points);
    const markers = canvas.locator('.shop-marker');
    await expect(markers).toHaveCount(2);
    await expect(canvas.locator('.shop-caption:visible .shop-caption-price')).toHaveText(['150 zł', '290 zł']);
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

  test('mapa i katalog zachowują termin, polskie znaki i nowe wyszukiwanie po zmianie filtra', async ({ page }) => {
    await page.goto('/products?category=Rowery&search=Las%20%26%20%C5%82%C4%85ka&city=Gdynia&unknown=extra', { waitUntil: 'domcontentloaded' });
    await waitForCustomerPageReady(page);
    await page.getByRole('button', { name: 'Weekend', exact: true }).click();
    await expect(page.getByTestId('catalog-current-period')).toContainText('2 dni');
    const mapLink = page.getByTestId('catalog-map');
    await expect(mapLink).toHaveAttribute('href', /pickup=.+returnAt=/);
    const href = await mapLink.getAttribute('href');
    await expect(page.locator('.sr-header-nav a[href^="map"]')).toHaveAttribute('href', href!);
    await expect(page.locator('.sr-sidebar-link[href^="map"]').first()).toHaveAttribute('href', href!);
    const list = new URL(page.url()).searchParams;
    await mapLink.click();
    await waitForCustomerPageReady(page);
    await expect(page.locator('#rental-map.leaflet-container')).toBeVisible();
    await expect(page.locator('#map-results[aria-busy="false"]')).toBeVisible();
    const params = new URL(page.url()).searchParams;
    for (const key of ['pickup', 'returnAt', 'city', 'category', 'search']) {
      expect(list.get(key)).toBeTruthy();
      expect(params.get(key)).toBe(list.get(key));
    }
    expect(params.has('unknown')).toBe(false);
    const search = page.getByRole('searchbox', { name: 'Szukaj sprzętu' });
    await expect(search).toHaveValue('Las & łąka');
    await search.fill('Rower Łódź');
    await page.getByRole('checkbox', { name: 'Tylko dostępne' }).check();
    await expect(page).toHaveURL(/available=true/);
    await expect(page.locator('.map-filters')).toContainText('Rower Łódź');
    await expect(page.locator('.sr-header-nav a[href^="products"]')).toHaveAttribute('href', /available=true/);
    await expect(page.locator('#map-results[aria-busy="false"]')).toBeVisible();
    await expect(page.locator('#map-results [role="alert"]')).toHaveCount(0);
    await page.getByTestId('map-catalog').click();
    await waitForCustomerPageReady(page);
    await expect(page.locator('.products-active-filters')).toContainText('Rower Łódź');
    const again = new URL(page.url()).searchParams;
    for (const key of ['pickup', 'returnAt', 'city', 'category']) expect(again.get(key)).toBe(list.get(key));
    expect(again.get('available')).toBe('true');

    // A delayed edit intended for the former page cannot replace this entry.
    const current = page.url();
    const accepted = await page.evaluate(previous =>
      (window as any).srReplaceCatalogQuery(previous, 'map?search=starsza'), href!);
    expect(accepted).toBe(false);
    await expect(page).toHaveURL(current);
    await page.goBack();
    await waitForCustomerPageReady(page);
    await expect(page.locator('.map-filters')).toContainText('Rower Łódź');
    await expect(page.getByRole('checkbox', { name: 'Tylko dostępne' })).toBeChecked();
    await page.goForward();
    await waitForCustomerPageReady(page);
    await expect(page).toHaveURL(current);
    await expect(page.locator('.products-active-filters')).toContainText('Rower Łódź');
  });

  test('wspólny znacznik pozwala wybrać drugi punkt z klawiatury także po przybliżeniu', async ({ page }) => {
    await page.setViewportSize({ width: 320, height: 740 });
    await page.goto('/map', { waitUntil: 'domcontentloaded' });
    await waitForCustomerPageReady(page);
    const canvas = page.locator('#rental-map.leaflet-container');
    await expect(canvas.locator('.leaflet-tile-loaded').first()).toBeVisible();
    await expect(page.locator('#map-results[aria-busy="false"]')).toBeVisible();
    const shops = [
      { tenantId: '539b2329-77fa-4def-b087-00d32f2213ab', tenantName: 'Port rowerowy', lat: 54.52, lon: 18.53, productCount: 2, availableCount: 1 },
      { tenantId: '5a9a2826-8a12-482f-b983-05bd44161f79', tenantName: 'Przystań kajakowa', lat: 54.52, lon: 18.53, productCount: 3, availableCount: 2 }
    ];
    await page.evaluate(rows => {
      (window as any).leafletMap.addShopMarkers('rental-map', rows);
    }, shops);
    const marker = canvas.locator('.shop-marker');
    await expect(marker).toHaveCount(1);
    await marker.press('Enter');
    const picker = canvas.getByRole('combobox', { name: 'Wybierz wypożyczalnię w tym miejscu' });
    await expect(picker).toBeFocused();
    await picker.selectOption(shops[1].tenantId);
    await expect(canvas.locator('.shop-popup-title')).toHaveText(shops[1].tenantName);
    await canvas.locator('.leaflet-control-zoom-in').click();
    await expect(canvas.locator('.shop-popup-title')).toHaveText(shops[1].tenantName);
    const offer = canvas.getByRole('link', { name: 'Zobacz ofertę' });
    await expect(offer).toHaveAttribute('href', new RegExp('tenantId=' + shops[1].tenantId + '$'));
    await picker.press('Escape');
    await expect(picker).toHaveCount(0);
    await expect(marker).toBeFocused();
    await marker.press('Enter');
    await canvas.getByRole('button', { name: 'Zamknij', exact: true }).press('Enter');
    await expect(marker).toBeFocused();
    expect(await page.evaluate(() => document.documentElement.scrollWidth <= document.documentElement.clientWidth)).toBe(true);
  });

  test('pozycja na mapie wraca po odświeżeniu i znika po wyczyszczeniu bez dodawania współrzędnych do odnośników', async ({ page }) => {
    await page.setViewportSize({ width: 390, height: 844 });
    await page.goto('/map?category=Narty', { waitUntil: 'domcontentloaded' });
    await waitForCustomerPageReady(page);
    const canvas = page.locator('#rental-map.leaflet-container');
    await expect(canvas.locator('.leaflet-tile-loaded').first()).toBeVisible();
    await canvas.click({ position: { x: 122, y: 120 } });
    await expect(page.locator('.map-position')).toBeVisible();
    const saved = await page.evaluate(() => localStorage.getItem('userLocation'));
    expect(saved).toBeTruthy();
    await page.getByRole('combobox', { name: 'Promień na mapie' }).selectOption('5');
    await expect(page.getByRole('button', { name: 'Usuń limit odległości' })).toBeVisible();
    await expect(page.getByTestId('map-catalog')).toHaveAttribute('href', 'products?category=Narty');
    await page.reload({ waitUntil: 'domcontentloaded' });
    await waitForCustomerPageReady(page);
    await expect(canvas.locator('.user-location-marker')).toBeVisible();
    await expect(page.locator('.map-position')).toBeVisible();
    expect(await page.evaluate(() => localStorage.getItem('userLocation'))).toBe(saved);
    await page.getByRole('button', { name: 'Wyczyść', exact: true }).click();
    await expect(page.locator('.map-position')).toHaveCount(0);
    await expect(canvas.locator('.user-location-marker')).toHaveCount(0);
    expect(await page.evaluate(() => localStorage.getItem('userLocation'))).toBeNull();
    await page.reload({ waitUntil: 'domcontentloaded' });
    await waitForCustomerPageReady(page);
    await expect(page.getByRole('button', { name: 'Użyj mojej lokalizacji' })).toBeEnabled();
    await expect(canvas.locator('.user-location-marker')).toHaveCount(0);
    await expect(page.getByTestId('map-catalog')).toHaveAttribute('href', 'products?category=Narty');
    const audit = await new AxeBuilder({ page }).include('.map-page')
      .withTags(['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa']).analyze();
    expect(audit.violations.map(v => [v.id, v.nodes.map(n => n.target)])).toEqual([]);
  });

  test('podpowiedź wyszukiwania ma czytelny kontrast na telefonie i pulpicie w obu motywach', async ({ page }) => {
    await page.goto('/products', { waitUntil: 'domcontentloaded' });
    await waitForCustomerPageReady(page);
    const root = page.locator('html');
    for (const width of [1440, 320]) {
      await page.setViewportSize({ width, height: 810 });
      if (width === 320) await page.locator('.products-mobile-filter-btn').click();
      const input = page.locator('input[placeholder="Nazwa sprzętu"]:visible');
      await expect(input).toBeVisible();
      for (const dark of [false, true]) {
        if (((await root.getAttribute('data-theme')) === 'dark') !== dark) {
          await page.locator('.sr-theme-toggle').click();
        }
        if (dark) await expect(root).toHaveAttribute('data-theme', 'dark');
        else await expect(root).not.toHaveAttribute('data-theme', 'dark');

        // The text colour alone misses the opacity applied by the input library.
        // https://www.w3.org/TR/WCAG22/#dfn-relative-luminance
        await expect.poll(() => input.evaluate(element => {
          const rgb = (css: string) => css.match(/[\d.]+/g)!.map(Number);
          const blend = (front: number[], back: number[], opacity = 1) => {
            const alpha = (front[3] ?? 1) * opacity;
            return front.slice(0, 3).map((value, i) => value * alpha + back[i] * (1 - alpha));
          };
          const luminance = (color: number[]) => color.reduce((sum, value, i) => {
            const c = value / 255;
            const channel = c <= .04045 ? c / 12.92 : ((c + .055) / 1.055) ** 2.4;
            return sum + channel * [.2126, .7152, .0722][i];
          }, 0);
          const layers: number[][] = [];
          for (let node: Element | null = element; node; node = node.parentElement)
            layers.push(rgb(getComputedStyle(node).backgroundColor));
          const background = layers.reduceRight((base, layer) => blend(layer, base), [255, 255, 255]);
          const text = getComputedStyle(element, '::placeholder');
          const actual = blend(rgb(text.color), background, Number(text.opacity));
          const ratio = (luminance(actual) + .05) / (luminance(background) + .05);
          return Math.max(ratio, 1 / ratio);
        }), { message: 'Kontrast podpowiedzi przy szerokości ' + width + ' px, ciemny motyw ' + dark })
          .toBeGreaterThanOrEqual(4.5);
      }
    }
  });
});

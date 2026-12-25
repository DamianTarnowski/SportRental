import { test, expect, act, sandboxedLaunchOptions } from '../kombajn-fixture.mjs';
import { signInAsDemo, waitForBlazorReady } from '../helpers/demo';

// The Chromium test process is isolated from hardware. No webcam, microphone
// or network media service is used.
test.use({
  launchOptions: sandboxedLaunchOptions({
    args: ['--use-fake-device-for-media-stream', '--use-fake-ui-for-media-stream'],
  }, 'chromium'),
});

test.describe('Skaner kodów kreskowych', () => {
  test('skaner zwalnia kamerę po zatrzymaniu i pozwala użyć jej ponownie', async ({ page }) => {
    await signInAsDemo(page);
    await page.goto('/admin/barcode-scanner', { waitUntil: 'domcontentloaded' });
    await waitForBlazorReady(page);
    const scanner = page.locator('.qr-scanner-container');
    const video = scanner.locator('video');
    const start = scanner.getByRole('button', { name: 'Uruchom', exact: true });
    const stop = scanner.getByRole('button', { name: 'Stop', exact: true });

    for (let cycle = 0; cycle < 2; cycle++) {
      await expect(start).toBeVisible();
      await act(page, () => start.click());
      await expect(video).toBeVisible();
      await expect(stop).toBeVisible();
      const track = await video.evaluateHandle((element: HTMLVideoElement) =>
        (element.srcObject as MediaStream).getVideoTracks()[0]);
      try {
        expect(await track.evaluate(value => value.readyState)).toBe('live');
        await act(page, () => stop.click());
        await expect(start).toBeVisible();
        expect(await track.evaluate(value => value.readyState)).toBe('ended');
        await expect(video).toHaveCount(0);
        await expect(scanner.locator('.qr-scanner-error')).toHaveCount(0);
      } finally {
        await track.dispose();
      }
    }
  });

  test('zmiana widoku zatrzymuje poprzedni strumień, a późny demontaż nie zatrzymuje nowego', async ({ page }) => {
    await signInAsDemo(page);
    // Exercise the real JavaScript bridge with two independent containers.
    // The second render and disposal may arrive in either order across circuits.
    const states = await page.evaluate(async () => {
      const bridge = (window as unknown as { QrScanner: {
        init(id: string, callback: { invokeMethodAsync(): Promise<void> }): Promise<{ success: boolean }>;
        start(back: boolean, id: string): Promise<{ success: boolean }>;
        dispose(id: string): Promise<void>;
      } }).QrScanner;
      const slots = ['reader-first', 'reader-next'].map(id => {
        const node = document.createElement('div');
        node.id = id;
        node.style.width = '380px';
        document.body.appendChild(node);
        return node;
      });
      const open = async (container: HTMLDivElement) => {
        const result = await bridge.init(container.id, { invokeMethodAsync: async () => {} });
        if (!result.success || !(await bridge.start(true, container.id)).success)
          throw new Error('Nie udało się uruchomić testowego strumienia.');
        const camera = container.querySelector('video')!.srcObject as MediaStream;
        return camera.getVideoTracks()[0];
      };
      const [old, current] = slots;
      try {
        const previous = await open(old);
        const initial = previous.readyState;
        const latest = await open(current);
        await bridge.dispose(old.id);
        const afterSwitch = [previous.readyState, latest.readyState];
        await bridge.dispose(current.id);
        return [initial, ...afterSwitch, latest.readyState];
      } finally {
        for (const slot of slots) {
          await bridge.dispose(slot.id);
          slot.remove();
        }
      }
    });
    expect(states).toEqual(['live', 'ended', 'live', 'ended']);
  });
});

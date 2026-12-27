import { vi } from 'vitest';

/**
 * Runs every interval of `intervalMs` (a poll of the component under test) after a few milliseconds instead, so a test does not
 * wait for it in real seconds. Call before the render; `restoreMocks` puts `setInterval` back after the test.
 */
export function shortenInterval(intervalMs: number): void {
  const schedule = window.setInterval.bind(window);
  vi.spyOn(window, 'setInterval').mockImplementation(
    ((handler: TimerHandler, timeout?: number, ...args: unknown[]) =>
      schedule(handler, timeout === intervalMs ? 20 : timeout, ...args)) as typeof window.setInterval);
}

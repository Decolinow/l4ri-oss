let region: HTMLElement | null = null;

/**
 * Says `message` to a screen reader. One live region stays in the page: a region added together with its text is often not read.
 */
export function announce(message: string): void {
  if (!region?.isConnected) {
    region = document.createElement('div');
    region.className = 'sr-only';
    region.setAttribute('role', 'status');
    region.setAttribute('aria-live', 'polite');
    document.body.appendChild(region);
  }
  const target = region;
  target.textContent = '';
  window.setTimeout(() => { target.textContent = message; }, 50);
}

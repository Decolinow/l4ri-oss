import React from 'react';
import { act, cleanup, fireEvent, render, screen, within } from '@testing-library/react';
import { afterEach, expect, test, vi } from 'vitest';
import { LariTabs } from '../../../../dist/design-system/components/LariTabs.js';

// antd decides once per page whether the user agent is a phone (and then draws no "more" menu of its own), so this file
// is the phone one: LariTabs.desktop.test.tsx covers the desktop user agent.
Object.defineProperty(window.navigator, 'userAgent', {
  configurable: true,
  value: 'Mozilla/5.0 (Linux; Android 14; Pixel 8) AppleWebKit/537.36 Mobile Safari/537.36',
});

const tabs = [
  { id: 'overview', label: 'Overview' },
  { id: 'accounts', label: 'Accounts & channels' },
  { id: 'characters', label: 'Characters', count: 1 },
  { id: 'policies', label: 'Policies' },
];

/** jsdom has no layout: report a tab list wider than its window, and a viewport that is (or is not) a phone. */
function stubLayout({ narrow, overflowing }: { narrow: boolean; overflowing: boolean }) {
  vi.spyOn(window, 'matchMedia').mockImplementation((query: string) => ({
    matches: narrow && query.includes('max-width'),
    media: query,
    onchange: null,
    addListener: vi.fn(),
    removeListener: vi.fn(),
    addEventListener: vi.fn(),
    removeEventListener: vi.fn(),
    dispatchEvent: vi.fn(),
  }));
  vi.spyOn(HTMLElement.prototype, 'offsetWidth', 'get').mockImplementation(function offsetWidth(this: HTMLElement) {
    if (this.classList.contains('ant-tabs-nav-wrap')) return 300;
    if (this.classList.contains('ant-tabs-nav-list')) return overflowing ? 520 : 240;
    return 0;
  });
}

/** The bar re-measures when antd drops its own button, one microtask after the first render. */
const settle = () => act(async () => { await Promise.resolve(); });

afterEach(() => {
  cleanup();
});

test('on a phone, tabs that do not fit get an "All sections" menu that switches the tab', async () => {
  stubLayout({ narrow: true, overflowing: true });
  const onChange = vi.fn();
  const { container } = render(<LariTabs tabs={tabs} activeId="overview" onChange={onChange} ariaLabel="Brand sections" />);

  // antd draws no "more" menu for a phone user agent: this is the only way to the hidden tabs besides scrolling.
  expect(container.querySelector('.ant-tabs-nav-more')).toBeNull();
  const trigger = await screen.findByRole('button', { name: /All sections/ });
  expect(trigger).toHaveAttribute('aria-haspopup', 'menu');
  fireEvent.click(trigger);
  const menu = screen.getByRole('menu');
  expect(within(menu).getAllByRole('menuitem').map((item) => item.textContent)).toEqual([
    'Overview', 'Accounts & channels', 'Characters (1)', 'Policies',
  ]);
  fireEvent.click(within(menu).getByRole('menuitem', { name: /Accounts/ }));
  expect(onChange).toHaveBeenCalledWith('accounts');
});

test('the phone menu is not offered when every tab fits, or on a wide window', async () => {
  stubLayout({ narrow: true, overflowing: false });
  const first = render(<LariTabs tabs={tabs} activeId="overview" onChange={() => undefined} />);
  await settle();
  expect(screen.queryByRole('button', { name: /All sections/ })).not.toBeInTheDocument();
  first.unmount();
  vi.restoreAllMocks();
  stubLayout({ narrow: false, overflowing: true });
  render(<LariTabs tabs={tabs} activeId="overview" onChange={() => undefined} />);
  await settle();
  expect(screen.queryByRole('button', { name: /All sections/ })).not.toBeInTheDocument();
});

test('keeps the extra content of the bar next to the phone menu', async () => {
  stubLayout({ narrow: true, overflowing: true });
  render(<LariTabs tabs={tabs} activeId="overview" onChange={() => undefined} extra={<button type="button">Add</button>} />);
  expect(await screen.findByRole('button', { name: /All sections/ })).toBeInTheDocument();
  expect(screen.getByRole('button', { name: 'Add' })).toBeInTheDocument();
});

test('a bar scrolled to one side shows a focusable cue that brings the next cut-off tab into view', async () => {
  stubLayout({ narrow: true, overflowing: true });
  const { container } = render(<LariTabs tabs={tabs} activeId="overview" onChange={() => undefined} />);
  await settle();

  const wrap = container.querySelector('.ant-tabs-nav-wrap') as HTMLElement;
  const buttons = Array.from(container.querySelectorAll<HTMLElement>('.ant-tabs-tab-btn'));
  vi.spyOn(wrap, 'getBoundingClientRect').mockReturnValue({ left: 0, right: 300 } as DOMRect);
  buttons.forEach((button, index) => {
    vi.spyOn(button, 'getBoundingClientRect').mockReturnValue({ left: index * 100, right: index * 100 + 100 } as DOMRect);
  });
  await act(async () => { wrap.classList.add('ant-tabs-nav-wrap-ping-right'); });
  const cue = await screen.findByRole('button', { name: 'Show more tabs' });
  expect(screen.queryByRole('button', { name: 'Show earlier tabs' })).not.toBeInTheDocument();
  fireEvent.click(cue);
  expect(buttons[3]).toHaveFocus();

  await act(async () => { wrap.classList.remove('ant-tabs-nav-wrap-ping-right'); });
  expect(screen.queryByRole('button', { name: 'Show more tabs' })).not.toBeInTheDocument();
});

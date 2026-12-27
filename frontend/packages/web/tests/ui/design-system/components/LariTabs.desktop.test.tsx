import React from 'react';
import { cleanup, render, screen } from '@testing-library/react';
import { afterEach, expect, test, vi } from 'vitest';
import { LariTabs } from '../../../../dist/design-system/components/LariTabs.js';

const tabs = [
  { id: 'overview', label: 'Overview' },
  { id: 'accounts', label: 'Accounts & channels' },
  { id: 'characters', label: 'Characters' },
];

afterEach(() => {
  cleanup();
});

test('the overflow button of the tab bar that antd draws on a desktop browser has an accessible name', () => {
  const { container } = render(<LariTabs tabs={tabs} activeId="overview" onChange={() => undefined} ariaLabel="Brand sections" />);
  expect(container.querySelector('.ant-tabs-nav-more')).toHaveAttribute('aria-label', 'More tabs');
  expect(screen.getByRole('tablist', { name: 'Brand sections' })).toBeInTheDocument();
});

test('a narrow desktop window offers "All sections" in place of antd\'s "more" button', () => {
  vi.spyOn(window, 'matchMedia').mockImplementation((query: string) => ({
    matches: query.includes('max-width'),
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
    if (this.classList.contains('ant-tabs-nav-list')) return 520;
    return 0;
  });
  render(<LariTabs tabs={tabs} activeId="overview" onChange={() => undefined} />);
  expect(screen.getByRole('button', { name: /All sections/ })).toBeInTheDocument();
});

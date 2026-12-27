import { render, screen } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { LariTabs } from './LariTabs';

describe('LariTabs phone menu', () => {
  afterEach(() => vi.restoreAllMocks());

  it('says the tab the person is on', () => {
    vi.spyOn(window, 'matchMedia').mockImplementation((query) => ({ matches: true, media: query, addEventListener: () => undefined, removeEventListener: () => undefined, addListener: () => undefined, removeListener: () => undefined, onchange: null, dispatchEvent: () => false }));
    vi.spyOn(HTMLElement.prototype, 'offsetWidth', 'get').mockImplementation(function offsetWidth(this: HTMLElement) {
      return this.classList.contains('ant-tabs-nav-list') ? 900 : 300;
    });
    render(<LariTabs tabs={[{ id: 'a', label: 'Channels' }, { id: 'b', label: 'Productions' }]} activeId="b" onChange={() => undefined} />);
    expect(screen.getByRole('button', { name: /Productions All sections/ })).toBeInTheDocument();
  });
});

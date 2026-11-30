import { act, render, screen } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, test, vi } from 'vitest';
import { LariLoader, LariLoaderGate, LariSkeleton } from '../../../../src/design-system/components/LariLoader';
import { LariLoading } from '../../../../src/design-system/components/LariLoading';

function mockReducedMotion(matches: boolean) {
  vi.mocked(window.matchMedia).mockImplementation((query: string) => ({
    matches: matches && query.includes('prefers-reduced-motion'),
    media: query,
    onchange: null,
    addListener: vi.fn(),
    removeListener: vi.fn(),
    addEventListener: vi.fn(),
    removeEventListener: vi.fn(),
    dispatchEvent: vi.fn(),
  }) as unknown as MediaQueryList);
}

describe('LariLoader', () => {
  beforeEach(() => vi.useFakeTimers());
  afterEach(() => vi.useRealTimers());

  test.each(['screen', 'page', 'inline'] as const)('the %s variant is a polite busy status with the mark and an accessible name', (variant) => {
    const { container } = render(<LariLoader variant={variant} delayMs={0} />);
    const status = screen.getByRole('status');
    expect(status).toHaveAttribute('aria-busy', 'true');
    expect(status).toHaveAttribute('aria-live', 'polite');
    expect(status).toHaveClass('lari-loader', `lari-loader--${variant}`);
    expect(status).toHaveTextContent('Loading');
    // The mark is decorative: the label carries the meaning.
    expect(container.querySelector('svg.lari-loader__mark')).toHaveAttribute('aria-hidden', 'true');
    expect(container.querySelector('.lari-mark__l')).not.toBeNull();
    expect(container.querySelector('.lari-mark__spark')).not.toBeNull();
    expect(container.querySelector('.lari-mark__arc')).not.toBeNull();
  });

  test('a visible label replaces the hidden one; a hidden label is only for assistive technology', () => {
    const { rerender } = render(<LariLoader delayMs={0} label="Loading prices..." />);
    expect(screen.getByText('Loading prices...')).toHaveClass('lari-loader__label');
    expect(screen.queryByText('Loading')).toBeNull();
    rerender(<LariLoader delayMs={0} hiddenLabel="Saving" />);
    expect(screen.getByText('Saving')).toHaveClass('sr-only');
  });

  test('waits the delay before showing the mark, so a fast load never flashes', () => {
    render(<LariLoader label="Loading agents" />);
    const status = screen.getByRole('status');
    // The box exists (the layout does not jump) but is hidden and empty.
    expect(status).toHaveClass('lari-loader--pending');
    expect(screen.queryByText('Loading agents')).toBeNull();
    act(() => { vi.advanceTimersByTime(149); });
    expect(screen.queryByText('Loading agents')).toBeNull();
    act(() => { vi.advanceTimersByTime(2); });
    expect(screen.getByText('Loading agents')).toBeInTheDocument();
    expect(status).not.toHaveClass('lari-loader--pending');
  });

  test('delayMs shows the loader at once when 0 and honours a custom delay', () => {
    const { unmount } = render(<LariLoader label="Now" delayMs={0} />);
    expect(screen.getByText('Now')).toBeInTheDocument();
    unmount();
    render(<LariLoader label="Later" delayMs={400} />);
    act(() => { vi.advanceTimersByTime(399); });
    expect(screen.queryByText('Later')).toBeNull();
    act(() => { vi.advanceTimersByTime(1); });
    expect(screen.getByText('Later')).toBeInTheDocument();
  });

  test('prefers-reduced-motion switches to the static mark class', () => {
    mockReducedMotion(true);
    render(<LariLoader delayMs={0} />);
    expect(screen.getByRole('status')).toHaveClass('lari-loader--reduced-motion');
  });

  test('motion stays on without the preference', () => {
    mockReducedMotion(false);
    render(<LariLoader delayMs={0} />);
    expect(screen.getByRole('status')).not.toHaveClass('lari-loader--reduced-motion');
  });

  test('the gate shows the loader while loading and the content afterwards', () => {
    const { rerender } = render(<LariLoaderGate loading delayMs={0} label="Loading things"><p>Things</p></LariLoaderGate>);
    expect(screen.getByText('Loading things')).toBeInTheDocument();
    expect(screen.queryByText('Things')).toBeNull();
    rerender(<LariLoaderGate loading={false} delayMs={0} label="Loading things"><p>Things</p></LariLoaderGate>);
    expect(screen.getByText('Things')).toBeInTheDocument();
    expect(screen.queryByRole('status')).toBeNull();
  });

  test('the legacy LariLoading renders the page loader with its label at once', () => {
    render(<LariLoading label="Loading skills" className="integration-loading" />);
    expect(screen.getByRole('status')).toHaveClass('lari-loader--page');
    expect(screen.getByText('Loading skills')).toBeInTheDocument();
  });

  test('the skeleton announces one label and draws the requested rows', () => {
    const { container } = render(<LariSkeleton rows={3} label="Loading table" />);
    expect(screen.getByRole('status')).toHaveAttribute('aria-busy', 'true');
    expect(screen.getByText('Loading table')).toHaveClass('sr-only');
    expect(container.querySelectorAll('.lari-skeleton__row')).toHaveLength(3);
  });
});

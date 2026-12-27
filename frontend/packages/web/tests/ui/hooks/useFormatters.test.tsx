import React from 'react';
import { render, renderHook } from '@testing-library/react';
import { describe, expect, it } from 'vitest';
import { LariLocaleProvider } from '../../../dist/design-system/theme/LariLocaleProvider.js';
import { useAdminFormatters, useFormatters } from '../../../dist/hooks/useFormatters.js';

const plain = (value: string) => value.replace(/[  ]/g, ' ');

function withLocale(props: { locale?: string; currency?: string; timeZone?: string }) {
  return ({ children }: { children: React.ReactNode }) => (
    <LariLocaleProvider {...props}>{children}</LariLocaleProvider>
  );
}

describe('useFormatters', () => {
  it('formats as en-US, UTC and without a currency outside a provider', () => {
    const { result } = renderHook(() => useFormatters());
    expect(result.current.locale).toBe('en-US');
    expect(result.current.formatNumber(32000)).toBe('32,000');
    expect(result.current.formatDate('2026-11-18T01:30:00Z', 'date')).toBe('11/18/2026');
    expect(result.current.formatMoney(1500, 'USD')).toBe('$1,500.00');
    expect(result.current.formatMoney(1500)).toBe('1,500.00');
  });

  it('binds the tenant locale, currency and time zone', () => {
    const { result } = renderHook(() => useFormatters(), {
      wrapper: withLocale({ locale: 'pt-BR', currency: 'BRL', timeZone: 'America/Sao_Paulo' }),
    });
    expect(result.current.formatNumber(32000)).toBe('32.000');
    expect(plain(result.current.formatMoney(1234.56))).toBe('R$ 1.234,56');
    expect(plain(result.current.formatMoney(10, 'USD'))).toBe('US$ 10,00');
    expect(result.current.formatDate('2026-11-18T01:30:00Z', 'datetime')).toBe('17/11/2026, 22:30:00');
    expect(result.current.formatDate('2026-11-18T01:30:00Z')).toBe('17/11/2026, 22:30:00');
    expect(result.current.formatDate('2026-11-18T01:30:00Z', 'date', 'UTC')).toBe('18/11/2026');
    expect(plain(result.current.formatDate('2026-11-18T01:30:00Z', 'date', undefined, { weekday: 'short', day: '2-digit' }))).toBe('ter., 17');
    expect(result.current.formatTime('2026-11-18T13:05:00Z')).toBe('10:05');
    expect(result.current.pluralize(1, 'item', 'items')).toBe('item');
    expect(result.current.pluralize(3, 'item', 'items')).toBe('items');
  });

  it('keeps the same object while the settings are unchanged', () => {
    const { result, rerender } = renderHook(() => useFormatters(), {
      wrapper: withLocale({ locale: 'de-DE' }),
    });
    const first = result.current;
    rerender();
    expect(result.current).toBe(first);
  });

  it('follows a locale change', () => {
    function Probe() {
      return <span data-testid="n">{useFormatters().formatNumber(1234.5)}</span>;
    }
    const { getByTestId, rerender } = render(<LariLocaleProvider locale="en-US"><Probe /></LariLocaleProvider>);
    expect(getByTestId('n')).toHaveTextContent('1,234.5');
    rerender(<LariLocaleProvider locale="pt-BR"><Probe /></LariLocaleProvider>);
    expect(getByTestId('n')).toHaveTextContent('1.234,5');
  });
});

describe('useAdminFormatters', () => {
  it('writes numbers and money in the Administration pattern and dates in the Regional locale, in the tenant time zone and currency', () => {
    const { result } = renderHook(() => useAdminFormatters(), {
      wrapper: withLocale({ locale: 'pt-BR', currency: 'BRL', timeZone: 'America/Sao_Paulo' }),
    });
    expect(result.current.locale).toBe('en-US');
    expect(result.current.formatNumber(4293268)).toBe('4,293,268');
    expect(plain(result.current.formatMoney(1234.56))).toBe('R$ 1,234.56');
    expect(plain(result.current.formatMoney(5.87, 'USD'))).toBe('US$ 5.87');
    expect(plain(result.current.formatPreciseMoney(0.00586884, 'USD'))).toBe('US$ 0.00586884');
    expect(result.current.formatDate('2026-12-09T21:15:29Z', 'date')).toMatch(/^9 de dez\.? de 2026$/);
    expect(result.current.formatDate('2026-12-09T21:15:29Z')).toMatch(/^9 de dez\.? de 2026,? 18:15$/);
    expect(result.current.formatDate('2026-12-09T21:15:29Z', 'time', 'UTC')).toBe('21:15:29');
    expect(result.current.formatTime('2026-11-18T13:05:00Z')).toBe('10:05');
    // The tenant formatters are not touched.
    const tenant = renderHook(() => useFormatters(), { wrapper: withLocale({ locale: 'pt-BR', currency: 'BRL' }) });
    expect(plain(tenant.result.current.formatMoney(1234.56))).toBe('R$ 1.234,56');
  });

  it('keeps the same object while the settings are unchanged', () => {
    const { result, rerender } = renderHook(() => useAdminFormatters(), { wrapper: withLocale({ locale: 'de-DE' }) });
    const first = result.current;
    rerender();
    expect(result.current).toBe(first);
  });
});

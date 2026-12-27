import { describe, expect, it } from 'vitest';
import {
  DISPLAY_LOCALE,
  currencyMinorDigits,
  formatDisplayCost,
  formatDisplayCostExact,
  formatDisplayCurrency,
  formatDisplayDate,
  formatDisplayMoney,
  formatDisplayPreciseMoney,
} from '../../../dist/utils/formatting.js';
import { formatPrice } from '../../../dist/features/admin-pricing/pricingModel.js';
import { formatUsageCost } from '../../../dist/features/admin-usage-analytics/usageCost.js';

// The pattern of the Administration screens: en-US separators, the symbol and a no-break space before the digits, `Dec 9, 2026`.
const NBSP = ' ';

describe('Administration money', () => {
  it('writes US dollars as US$ with a space, thousands commas and a decimal point', () => {
    expect(DISPLAY_LOCALE).toBe('en-US');
    expect(formatDisplayMoney(5.87, 'USD')).toBe(`US$${NBSP}5.87`);
    expect(formatDisplayMoney(1234567.5, 'USD')).toBe(`US$${NBSP}1,234,567.50`);
    expect(formatDisplayMoney(0, 'usd')).toBe(`US$${NBSP}0.00`);
    expect(formatDisplayMoney(-5.87, 'USD')).toBe(`-US$${NBSP}5.87`);
  });

  it('keeps the symbol of other currencies and spaces it from the digits', () => {
    expect(formatDisplayMoney(1234.5, 'BRL')).toBe(`R$${NBSP}1,234.50`);
    expect(formatDisplayMoney(10, 'EUR')).toBe(`€${NBSP}10.00`);
    expect(formatDisplayMoney(1500, 'JPY')).toBe(`¥${NBSP}1,500`);
    // A currency en-US has no symbol for is written by code, with one space (not two).
    expect(formatDisplayMoney(10, 'CHF')).toBe(`CHF${NBSP}10.00`);
  });

  it('handles tokens, a missing currency and a code Intl rejects', () => {
    expect(formatDisplayMoney(1500, 'TOKENS')).toBe('1,500 tokens');
    expect(formatDisplayMoney(1500, null)).toBe('1,500.00');
    expect(formatDisplayMoney(1500, '  ')).toBe('1,500.00');
    expect(formatDisplayMoney(12.5, 'NOT-A-CODE')).toBe('NOT-A-CODE 12.50');
  });

  it('does not write an amount under the smallest unit of the currency as zero', () => {
    expect(formatDisplayMoney(0.0005, 'USD')).toBe(`US$${NBSP}0.0005`);
    expect(formatDisplayMoney(-0.000012345, 'USD')).toBe(`-US$${NBSP}0.00001235`);
    expect(formatDisplayMoney(0.4, 'JPY')).toBe(`¥${NBSP}0.4`);
    expect(formatDisplayMoney(0.0004, null)).toBe('0.0004');
    expect(formatDisplayMoney(0.01, 'USD')).toBe(`US$${NBSP}0.01`);
  });

  it('keeps the digit rule the caller asks for and only changes the pattern', () => {
    expect(formatDisplayCurrency(0.00001725, 'USD', { maximumSignificantDigits: 4 })).toBe(`US$${NBSP}0.00001725`);
    expect(formatDisplayCurrency(12500, 'USD', { notation: 'compact', maximumFractionDigits: 1 })).toBe(`US$${NBSP}12.5K`);
    expect(formatDisplayCurrency(1.5, 'USD', { minimumFractionDigits: 2, maximumFractionDigits: 6 })).toBe(`US$${NBSP}1.50`);
    expect(() => formatDisplayCurrency(1, 'tokens')).toThrow(RangeError);
  });

  it('prints a precise cost with up to eight decimals', () => {
    expect(formatDisplayPreciseMoney(0.00586884, 'USD')).toBe(`US$${NBSP}0.00586884`);
    expect(formatDisplayPreciseMoney(5.87, 'USD')).toBe(`US$${NBSP}5.87`);
    expect(formatDisplayPreciseMoney(4293268, null)).toBe('4,293,268.00');
  });
});

describe('Administration dates', () => {
  const instant = '2026-12-09T21:15:29Z';

  it('writes a date as "Dec 9, 2026" and a time with a 24-hour clock', () => {
    expect(formatDisplayDate(instant, 'date', 'UTC')).toBe('Dec 9, 2026');
    expect(formatDisplayDate(instant, 'datetime', 'UTC')).toBe('Dec 9, 2026, 21:15');
    expect(formatDisplayDate(instant, 'time', 'UTC')).toBe('21:15:29');
    expect(formatDisplayDate('2026-12-09T00:05:00Z', 'time', 'UTC')).toBe('00:05:00');
  });

  it('uses the tenant time zone to decide the day and the hour, and survives bad values', () => {
    expect(formatDisplayDate(instant, 'datetime', 'America/Sao_Paulo')).toBe('Dec 9, 2026, 18:15');
    expect(formatDisplayDate('2026-12-10T01:30:00Z', 'date', 'America/Sao_Paulo')).toBe('Dec 9, 2026');
    expect(formatDisplayDate(instant, 'date', 'Not/AZone')).toMatch(/^Dec (9|10), 2026$/);
    expect(formatDisplayDate(null)).toBe('');
    expect(formatDisplayDate('not a date')).toBe('');
  });

  it('writes the same shape in the regional locale when one is given', () => {
    expect(formatDisplayDate(instant, 'date', 'UTC', undefined, 'pt-BR')).toMatch(/^9 de dez\.? de 2026$/);
    expect(formatDisplayDate(instant, 'datetime', 'UTC', undefined, 'en-US')).toBe('Dec 9, 2026, 21:15');
  });

  it('accepts explicit options for a chart header', () => {
    expect(formatDisplayDate(instant, 'date', 'UTC', { month: 'short', day: 'numeric' })).toBe('Dec 9');
  });
});

describe('Administration money uses the digits of the currency', () => {
  it('reads the minor unit of the currency', () => {
    const codes: (string | null)[] = ['USD', 'JPY', 'KWD', 'BHD', 'brl', null, 'TOKENS', 'NOT-A-CODE'];
    expect(codes.map((code) => currencyMinorDigits(code))).toEqual([2, 0, 3, 3, 2, 2, 2, 2]);
  });

  it('shows 0 decimals for JPY, 3 for KWD and 2 for USD, in the en-US pattern', () => {
    expect(formatDisplayMoney(1500, 'JPY')).toBe(`¥${NBSP}1,500`);
    expect(formatDisplayMoney(5.87, 'KWD')).toBe(`KWD${NBSP}5.870`);
    expect(formatDisplayMoney(1234.5, 'KWD')).toBe(`KWD${NBSP}1,234.500`);
    expect(formatDisplayMoney(5.87, 'USD')).toBe(`US$${NBSP}5.87`);
    expect(formatDisplayMoney(1234.5, 'BRL')).toBe(`R$${NBSP}1,234.50`);
  });

  it('keeps the currency digits as the least in a precise cost, with up to eight for a fraction of a unit', () => {
    expect(formatDisplayPreciseMoney(1500, 'JPY')).toBe(`¥${NBSP}1,500`);
    expect(formatDisplayPreciseMoney(5.87, 'KWD')).toBe(`KWD${NBSP}5.870`);
    expect(formatDisplayPreciseMoney(0.00586884, 'KWD')).toBe(`KWD${NBSP}0.00586884`);
    expect(formatDisplayPreciseMoney(5.87, 'USD')).toBe(`US$${NBSP}5.87`);
  });

  it('applies to usage costs and prices', () => {
    expect(formatUsageCost(1500, 'JPY')).toBe(`¥${NBSP}1,500`);
    expect(formatUsageCost(5.87, 'KWD')).toBe(`KWD${NBSP}5.870`);
    expect(formatUsageCost(4.5, 'USD')).toBe(`US$${NBSP}4.50`);
    expect(formatPrice(5.87, 'KWD', 'en-US')).toBe(`KWD${NBSP}5.870`);
    expect(formatPrice(1500, 'JPY', 'en-US')).toBe(`¥${NBSP}1,500`);
    expect(formatPrice(2.5, 'USD', 'en-US')).toBe(`US$${NBSP}2.50`);
  });
});

describe('Administration cost summary', () => {
  it('writes two decimals, and a lower bound under a cent, and keeps the exact value for the tooltip', () => {
    expect(formatDisplayCost(5.874, 'USD')).toBe(`US$${NBSP}5.87`);
    expect(formatDisplayCost(0, 'USD')).toBe(`US$${NBSP}0.00`);
    expect(formatDisplayCost(0.01, 'USD')).toBe(`US$${NBSP}0.01`);
    expect(formatDisplayCost(0.00586884, 'USD')).toBe(`< US$${NBSP}0.01`);
    expect(formatDisplayCostExact(0.00586884, 'USD')).toBe(`US$${NBSP}0.00586884`);
    expect(formatDisplayCost(0.4, 'JPY')).toBe(`< ¥${NBSP}1`);
    expect(formatDisplayCost(1500, 'TOKENS')).toBe('1,500 tokens');
  });
});

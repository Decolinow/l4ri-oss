import { describe, expect, test } from 'vitest';
import { formatDisplayDate, formatDisplayMoney } from '../../../dist/utils/formatting.js';

const spaced = (text: string) => text.replace(/\s/g, ' ');
const twoDecimals = { minimumFractionDigits: 2, maximumFractionDigits: 2 };

describe('display formats in a regional locale', () => {
  test('writes money in the locale it is given, with the same symbols', () => {
    expect(spaced(formatDisplayMoney(1234.5, 'BRL', twoDecimals, 'pt-BR'))).toBe('R$ 1.234,50');
    expect(spaced(formatDisplayMoney(5.87, 'USD', undefined, 'pt-BR'))).toBe('US$ 5,87');
    expect(formatDisplayMoney(1.5, null, twoDecimals, 'pt-BR')).toBe('1,50');
  });

  test('keeps the locale of a date when the time zone is unknown', () => {
    expect(formatDisplayDate('2026-12-09T12:00:00Z', 'date', 'Not/AZone', undefined, 'pt-BR')).toMatch(/dez/);
  });
});

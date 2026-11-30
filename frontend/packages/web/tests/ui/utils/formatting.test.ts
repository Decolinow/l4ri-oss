import { describe, expect, it } from 'vitest';
import {
  formatCost,
  formatDate,
  formatMoney,
  formatPreciseMoney,
  formatMessageTime,
  formatNumber,
  getInitials,
  markdownToHtml,
  mergeStreamingText,
  pluralize,
  toDateInputValue,
} from '../../../dist/utils/formatting.js';

describe('chat formatting', () => {
  it('replaces an earlier chunk when the provider sends cumulative text', () => {
    expect(mergeStreamingText('Hello! How can I', 'Hello! How can I assist you today?'))
      .toBe('Hello! How can I assist you today?');
  });

  it('appends incremental chunks and removes initial blank lines', () => {
    expect(mergeStreamingText('', '\n\nHello')).toBe('Hello');
    expect(mergeStreamingText('Hello', ' world')).toBe('Hello world');
  });

  it('does not discard a repeated suffix from a valid delta', () => {
    expect(mergeStreamingText('area', 'a')).toBe('areaa');
  });

  it('keeps a valid chunk even when the same text appeared earlier', () => {
    expect(mergeStreamingText('metadata', ' data'))
      .toBe('metadata data');
  });

  it('uses the first and last parts of the display name', () => {
    expect(getInitials('Ada Lovelace')).toBe('AL');
    expect(getInitials('Alan da Silva')).toBe('AS');
    expect(getInitials('Lari')).toBe('LA');
  });

  it('returns no time for an invalid timestamp', () => {
    expect(formatMessageTime('invalid')).toBe('');
  });

  describe('markdownToHtml', () => {
    it('converts markdown to sanitized html', () => {
      const markdown = '# Hello\nThis is **bold** and [link](https://example.com)';
      const html = markdownToHtml(markdown);
      expect(html).toContain('<h1>Hello</h1>');
      expect(html).toContain('<strong>bold</strong>');
      expect(html).toContain('<a href="https://example.com">link</a>');
    });

    it('handles tables', () => {
      const markdown = '| Col1 | Col2 |\n|------|------|\n| Val1 | Val2 |';
      const html = markdownToHtml(markdown);
      expect(html).toContain('<table>');
      expect(html).toContain('<th>Col1</th>');
      expect(html).toContain('<td>Val1</td>');
    });

    it('sanitizes malicious html', () => {
      const markdown = 'Click [here](javascript:alert("XSS")) or <script>alert("XSS")</script>';
      const html = markdownToHtml(markdown);
      expect(html).not.toContain('<script>');
      expect(html).not.toContain('javascript:');
    });
  });

  describe('toDateInputValue', () => {
    it('truncates an ISO timestamp to the date portion', () => {
      expect(toDateInputValue('2026-07-29T12:34:56Z')).toBe('2026-07-29');
    });
  });

  describe('formatNumber', () => {
    it('formats with thousands separators', () => {
      expect(formatNumber(1234567)).toBe('1,234,567');
    });
  });

  describe('formatCost', () => {
    it('formats a token amount', () => {
      expect(formatCost(1500, 'TOKENS')).toBe('1,500 tokens');
    });

    it('formats a known currency', () => {
      expect(formatCost(12.5, 'USD')).toBe('$12.50');
    });

    it('falls back to a plain number for an unknown currency code', () => {
      expect(formatCost(12.5, 'NOT_A_CURRENCY')).toBe('12.50 NOT_A_CURRENCY');
    });
  });
  describe('locale-aware formatters', () => {
    const plain = (value: string) => value.replace(/[  ]/g, ' ');

    it('formats numbers for an explicit locale and keeps the en-US default', () => {
      expect(formatNumber(1234567.5, 'en-US')).toBe('1,234,567.5');
      expect(formatNumber(1234567.5, 'pt-BR')).toBe('1.234.567,5');
      expect(plain(formatNumber(32000, 'fr-FR'))).toBe('32 000');
      expect(formatNumber(32000)).toBe('32,000');
    });

    it('formats money in en-US and pt-BR', () => {
      expect(formatMoney(1234.56, 'USD', 'en-US')).toBe('$1,234.56');
      expect(plain(formatMoney(1234.56, 'BRL', 'pt-BR'))).toBe('R$ 1.234,56');
      expect(plain(formatMoney(1234.56, 'EUR', 'de-DE'))).toBe('1.234,56 €');
    });

    it('shows up to eight decimals for a cost that is a fraction of a cent', () => {
      expect(formatPreciseMoney(0.00001725, 'USD', 'en-US')).toBe('$0.00001725');
      expect(formatPreciseMoney(1.5, 'USD', 'en-US')).toBe('$1.50');
      expect(formatPreciseMoney(0.123456789, 'USD', 'en-US')).toBe('$0.12345679');
      expect(plain(formatPreciseMoney(0.0000123, 'BRL', 'pt-BR'))).toBe('R$ 0,0000123');
      expect(formatPreciseMoney(1500, 'TOKENS', 'en-US')).toBe('1,500 tokens');
      expect(formatPreciseMoney(0.5, undefined, 'en-US')).toBe('0.50');
    });

    it('falls back to CODE amount for a currency Intl rejects', () => {
      expect(formatMoney(1234.56, 'NOT_A_CURRENCY', 'en-US')).toBe('NOT_A_CURRENCY 1,234.56');
      expect(formatMoney(1234.56, 'NOT_A_CURRENCY', 'pt-BR')).toBe('NOT_A_CURRENCY 1.234,56');
    });

    it('formats token amounts and amounts without a currency', () => {
      expect(formatMoney(1500, 'TOKENS', 'en-US')).toBe('1,500 tokens');
      expect(formatMoney(1500, 'TOKENS', 'pt-BR')).toBe('1.500 tokens');
      expect(formatMoney(1500, undefined, 'en-US')).toBe('1,500.00');
      expect(formatMoney(1500, null, 'pt-BR')).toBe('1.500,00');
    });

    it('formats dates in the requested kind and time zone', () => {
      const instant = '2026-11-18T01:30:00Z';
      expect(formatDate(instant, 'en-US', 'date', 'UTC')).toBe('11/18/2026');
      expect(formatDate(instant, 'en-US', 'date', 'America/Sao_Paulo')).toBe('11/17/2026');
      expect(plain(formatDate(instant, 'en-US', 'time', 'UTC'))).toBe('1:30:00 AM');
      expect(plain(formatDate(instant, 'en-US', 'datetime', 'UTC'))).toBe('11/18/2026, 1:30:00 AM');
      expect(formatDate(instant, 'pt-BR', 'datetime', 'America/Sao_Paulo')).toBe('17/11/2026, 22:30:00');
      expect(formatDate(instant, 'en-GB', 'date', 'Asia/Tokyo')).toBe('18/11/2026');
    });

    it('accepts Date objects and epoch milliseconds, and rejects invalid input', () => {
      expect(formatDate(new Date('2026-11-18T12:00:00Z'), 'en-US', 'date', 'UTC')).toBe('11/18/2026');
      expect(formatDate(Date.UTC(2026, 10, 18, 12), 'en-US', 'date', 'UTC')).toBe('11/18/2026');
      expect(formatDate('not a date', 'en-US', 'datetime')).toBe('');
      expect(formatDate(undefined, 'en-US', 'datetime')).toBe('');
      expect(formatDate(null, 'en-US', 'date')).toBe('');
    });

    it('ignores an invalid time zone instead of throwing', () => {
      expect(formatDate('2026-11-18T12:00:00Z', 'en-US', 'date', 'Mars/Olympus')).not.toBe('');
    });

    it('pluralizes by count', () => {
      expect(pluralize(1, 'item', 'items')).toBe('item');
      expect(pluralize(0, 'item', 'items')).toBe('items');
      expect(pluralize(2, 'item', 'items')).toBe('items');
      expect(pluralize(-1, 'item', 'items')).toBe('item');
    });

    it('keeps formatMessageTime default output and accepts a locale and time zone', () => {
      expect(formatMessageTime('2026-11-18T13:05:00Z', 'en-US', 'UTC')).toBe('13:05');
      expect(formatMessageTime('2026-11-18T13:05:00Z', 'pt-BR', 'America/Sao_Paulo')).toBe('10:05');
    });
  });
});

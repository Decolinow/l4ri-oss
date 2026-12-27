import { describe, expect, test } from 'vitest';
import { counterStartsAt, parseChatLimits } from '../../../../dist/features/chat/longInput.js';

describe('parseChatLimits', () => {
  test('reads the limits of the host', () => {
    expect(parseChatLimits({ inlineInputCharacters: 12_000, maxInputCharacters: 5_000_000, previewCharacters: 1_500 }))
      .toEqual({
        inlineInputCharacters: 12_000,
        maxInputCharacters: 5_000_000,
        imageUpload: { enabled: false, maxBytes: 0, contentTypes: [] },
      });
  });

  test('reads the picture upload of the host, and treats anything else as off', () => {
    const base = { inlineInputCharacters: 12_000, maxInputCharacters: 5_000_000 };
    expect(parseChatLimits({ ...base, imageUpload: { enabled: true, maxBytes: 10_485_760, contentTypes: ['image/png', 'image/webp', 'text/html'] } })?.imageUpload)
      .toEqual({ enabled: true, maxBytes: 10_485_760, contentTypes: ['image/png', 'image/webp'] });
    for (const imageUpload of [{ enabled: false, maxBytes: null, contentTypes: null }, { enabled: true }, { enabled: true, maxBytes: 5, contentTypes: ['text/html'] }, 'yes']) {
      expect(parseChatLimits({ ...base, imageUpload })?.imageUpload.enabled).toBe(false);
    }
  });

  test.each([
    [null],
    [[]],
    ['text'],
    [{ message: 'not found' }],
    [{ inlineInputCharacters: '12000', maxInputCharacters: 5_000_000 }],
    [{ inlineInputCharacters: 0, maxInputCharacters: 5_000_000 }],
    // The absolute limit is never below the inline one on a real host.
    [{ inlineInputCharacters: 12_000, maxInputCharacters: 1_000 }],
  ])('refuses an answer that is not the expected shape: %j', (value) => {
    expect(parseChatLimits(value)).toBeNull();
  });
});

describe('counterStartsAt', () => {
  test('is the usual 8,000 for the default limit and earlier for a smaller one', () => {
    expect(counterStartsAt(12_000)).toBe(8_000);
    expect(counterStartsAt(200_000)).toBe(8_000);
    expect(counterStartsAt(5_000)).toBe(3_333);
  });
});

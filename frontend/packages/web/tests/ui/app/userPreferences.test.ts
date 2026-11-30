import { act, renderHook } from '@testing-library/react';
import { beforeEach, describe, expect, test } from 'vitest';
import {
  useUserPreferences,
  CHAT_DISPLAY_MODE_STORAGE_KEY,
  DEFAULT_PREFERENCES,
  PREFERENCES_STORAGE_KEY,
  reloadPreferencesFromStorage,
  resetPreferences,
  resolveDensity,
  sanitizePreferences,
  updatePreferences,
} from '../../../dist/app/preferences/userPreferences.js';

beforeEach(() => {
  window.localStorage.clear();
  resetPreferences();
});

describe('sanitizePreferences', () => {
  test('falls back to the default for every invalid or unknown value', () => {
    expect(sanitizePreferences({ density: 'huge', sendMode: 3, locale: 'xx-XX', extra: 'x' })).toEqual(DEFAULT_PREFERENCES);
    expect(sanitizePreferences(null)).toEqual(DEFAULT_PREFERENCES);
    expect(sanitizePreferences('text')).toEqual(DEFAULT_PREFERENCES);
  });

  test('keeps valid values', () => {
    const result = sanitizePreferences({ density: 'compact', messageTextSize: 'large', locale: 'pt-BR', sendMode: 'modifier' });
    expect(result).toMatchObject({ density: 'compact', messageTextSize: 'large', locale: 'pt-BR', sendMode: 'modifier' });
  });
});

describe('preference store', () => {
  test('stores a change, and the chat display mode keeps its legacy key', () => {
    updatePreferences({ density: 'compact', chatDisplayMode: 'debug' });

    expect(window.localStorage.getItem(CHAT_DISPLAY_MODE_STORAGE_KEY)).toBe('debug');
    const stored = JSON.parse(window.localStorage.getItem(PREFERENCES_STORAGE_KEY) ?? '{}');
    expect(stored.density).toBe('compact');
    expect(stored.chatDisplayMode).toBeUndefined();
  });

  test('reads back after a reload and survives a damaged document', () => {
    const { result } = renderHook(() => useUserPreferences());
    act(() => updatePreferences({ messageTextSize: 'small' }));
    act(() => reloadPreferencesFromStorage());
    expect(result.current[0].messageTextSize).toBe('small');

    window.localStorage.setItem(PREFERENCES_STORAGE_KEY, '{not json');
    act(() => reloadPreferencesFromStorage());
    expect(result.current[0]).toEqual(DEFAULT_PREFERENCES);
  });

  test('never stores anything that looks like a secret', () => {
    updatePreferences({ density: 'compact' });

    const everything = JSON.stringify({ ...window.localStorage });
    expect(everything.toLowerCase()).not.toMatch(/password|token|secret/);
  });

  test('reset clears the stored values', () => {
    updatePreferences({ density: 'compact' });
    resetPreferences();

    expect(window.localStorage.getItem(PREFERENCES_STORAGE_KEY)).toBeNull();
  });
});

describe('resolveDensity', () => {
  test('the default keeps the host density; a choice wins', () => {
    expect(resolveDensity('default', 'comfortable')).toBe('comfortable');
    expect(resolveDensity('default', 'compact')).toBe('compact');
    expect(resolveDensity('compact', 'comfortable')).toBe('compact');
    expect(resolveDensity('comfortable', 'compact')).toBe('spacious');
  });
});

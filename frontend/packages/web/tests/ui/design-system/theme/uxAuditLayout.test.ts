import { readFileSync } from 'node:fs';
import path from 'node:path';
import { describe, expect, test } from 'vitest';
import { declarations } from './cssRules';
import { readAppStyles } from '../../../appStyles.mjs';

const css = readAppStyles('src').replace(/\/\*[\s\S]*?\*\//g, '');

describe('layout guards from the UX audit', () => {
  test('grids that hold tables use shrinkable tracks so a phone never scrolls sideways', () => {
    expect(declarations('.integration-shell')['grid-template-columns']).toBe('minmax(0, 1fr)');
    expect(declarations('.rag-workspace')['grid-template-columns']).toBe('minmax(0, 1fr)');
    // The single-column form of the collection grid, whichever breakpoint applies it.
    expect(css).toMatch(/\.rag-content-grid\s*\{\s*grid-template-columns:\s*minmax\(0, 1fr\);/);
  });

  test('the chat sidebar close button is hidden by default and only shown in the small-screen block', () => {
    expect(css).toMatch(/\.icon-button\.sidebar__close\s*\{\s*display:\s*none;/);
    expect(css).toMatch(/@media \(max-width: 920px\)\s*\{\s*\.icon-button\.sidebar__close\s*\{\s*display:\s*grid;/);
  });

  test('the knowledge hero follows the dark palette', () => {
    expect(declarations('.rag-hero').background).toContain('var(--lari-rag-hero-bg,');
    expect(declarations('.lari-theme--dark')['--lari-rag-hero-bg']).toContain('var(--ant-color-bg-container)');
  });
});

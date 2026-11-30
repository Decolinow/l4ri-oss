import { describe, expect, test } from 'vitest';
import { declarations } from './cssRules';

/**
 * The tool-call "Parameters" and "Result" blocks sit inside a details panel (an inset), so they are cards again: the card
 * surface with a border, and the theme's own ink for the label, the copy button and the code. A fixed dark hex surface
 * showed as a navy box on the neutral dark theme and a black box on the light one, and forced the label to a fixed light
 * ink; every colour now follows the theme tokens (their contrast is checked by tokenContrast.test.ts).
 */
const followsTheme = (value: string | undefined) => {
  expect(value, 'missing declaration').toBeDefined();
  expect(value).toMatch(/var\(--/);
  expect(value).not.toMatch(/#[0-9a-f]{3,8}\b|rgba?\(/i);
};

describe('tool-call code blocks follow the theme', () => {
  test('the block is a bordered card surface', () => {
    const block = declarations('.code-block');
    followsTheme(block.background);
    followsTheme(block.border);
  });

  test('the header label, the copy button and the code use theme ink', () => {
    followsTheme(declarations('.code-block .ant-card-head').color);
    followsTheme(declarations('.code-block .ant-card-head .ant-btn').color);
    followsTheme(declarations('.code-block pre').color);
  });

  test('the result block has no surface of its own', () => {
    expect(declarations('.code-block--result').background).toBeUndefined();
  });
});

describe('chat surface hierarchy', () => {
  test('cards use the card surface and details panels the inset surface', () => {
    for (const card of ['.tool-card', '.reasoning-card', '.delegation-card', '.action-group', '.agent-activity', '.composer']) {
      expect(declarations(card).background, card).toBe('var(--surface-card)');
    }
    for (const inset of ['.tool-card__details', '.reasoning-card__details', '.delegation-card__details', '.action-group__details']) {
      expect(declarations(inset).background, inset).toBe('var(--surface-inset)');
    }
  });

  test('status notices tint with the antd status tokens, not fixed light colours', () => {
    for (const notice of ['.approval', '.error-banner']) {
      const rule = declarations(notice);
      expect(rule.background, notice).toMatch(/^var\(--ant-color-(warning|error)-bg/);
      expect(rule.border, notice).toMatch(/var\(--ant-color-(warning|error)-border/);
    }
  });
});

import assert from 'node:assert/strict';
import { describe, it } from 'node:test';
import {
  lariBaseTokens,
  lariChartPalette,
  lariDarkSeedOverrides,
  lariDarkTokens,
  lariPresetTagText,
} from '../../dist/design-system/tokens/tokens.js';

// The antd-resolved contrast pairs are asserted in tests/ui/design-system/theme/tokenContrast.test.ts
// (they need the antd algorithm). These checks guard the plain constants and need no DOM.
describe('design-system token constants', () => {
  it('uses the same violet primary seed in dark as in light, #6957ef, and violet links in light', () => {
    assert.equal(lariDarkSeedOverrides.colorPrimary, '#6957ef');
    assert.equal(lariDarkTokens.colorPrimary, '#6957ef');
    assert.equal(lariBaseTokens.colorPrimary, '#6957ef');
    assert.equal(lariBaseTokens.colorLink, '#5846db');
  });

  it('keeps the refinement values for tertiary text and error text', () => {
    assert.equal(lariBaseTokens.colorTextTertiary, '#646c86');
    assert.equal(lariBaseTokens.colorErrorText, '#c93a50');
  });

  it('ships eight distinct chart colours and a tag label table for both themes', () => {
    assert.equal(lariChartPalette.length, 8);
    assert.equal(new Set(lariChartPalette).size, 8);
    assert.ok(Object.keys(lariPresetTagText.light).length > 0);
    assert.ok(Object.keys(lariPresetTagText.dark).length > 0);
  });
});

describe('control height tokens', () => {
  it('defaults every control to 40 px (44 large, 32 small) in both themes', async () => {
    const { lariControlTokens } = await import('../../dist/design-system/tokens/tokens.js');
    for (const tokens of [lariBaseTokens, lariDarkTokens]) {
      assert.equal(tokens.controlHeight, 40);
      assert.equal(tokens.controlHeightLG, 44);
      assert.equal(tokens.controlHeightSM, 32);
    }
    assert.equal(lariControlTokens.compact.controlHeight, 32);
    assert.equal(lariControlTokens.compact.controlHeightSM, 24);
  });
});

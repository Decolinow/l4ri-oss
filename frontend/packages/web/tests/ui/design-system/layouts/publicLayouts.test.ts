import { describe, expect, test } from 'vitest';
import * as ui from '../../../../dist/ui.js';

describe('@lari/web/ui layouts surface', () => {
  test('keeps LariPageHeader', () => {
    expect(typeof ui.LariPageHeader).toBe('function');
  });

  test('no longer exports LariAppShell (nothing used it; the application renders FrontendApplicationLayout)', () => {
    expect('LariAppShell' in ui).toBe(false);
  });
});

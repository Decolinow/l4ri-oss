import { readFileSync } from 'node:fs';
import path from 'node:path';
import { describe, expect, test } from 'vitest';
import { declarations } from './cssRules';

const root = path.resolve(__dirname, '../../../../src');
const read = (file: string) => readFileSync(path.join(root, file), 'utf8');

describe('admin list tables do not scroll sideways at 1280 and 1440 pixels', () => {
  test('long free text is clamped inside a bounded width instead of widening its column', () => {
    const clamped = declarations('.lari-clamped');
    expect(clamped['max-width']).toBe('340px');
    expect(clamped['-webkit-line-clamp']).toBe('2');
    expect(clamped.overflow).toBe('hidden');
    expect(declarations('.lari-clamped--w420')['max-width']).toBe('420px');
    expect(declarations('.lari-clamped--lines-3')['-webkit-line-clamp']).toBe('3');
    const cell = declarations('.lari-cell-clamp');
    expect(cell['max-width']).toBe('220px');
    expect(cell['text-overflow']).toBe('ellipsis');
    expect(cell['white-space']).toBe('nowrap');
  });

  test('the title cell of entity tables has a maximum width, so a long name or summary cannot stretch the table', () => {
    expect(declarations('.entity-table__title')['max-width']).toBe('440px');
    // 190px by default, narrower (140px) up to 1400px wide, where the document pane is 330px; the merged read gives the last rule.
    expect(declarations('.rag-workspace .entity-table__title', '(max-width: 1400px)')['max-width']).toBe('140px');
    expect(declarations('.rag-workspace .entity-table__title')['max-width']).toBeDefined();
  });

  test('the agents table clamps its description, the audit table its detail and the placeholders table wraps the whole description', () => {
    expect(read('features/admin-agents/AgentListPanel.tsx')).toMatch(/<LariClampedText text=\{catalogDescription\(agent\.description\)\}[^>]*maxWidth=\{\d+\}/);
    expect(read('features/admin-security-audit/AuditDetailCell.tsx')).toMatch(/<LariClampedText text={view.text}/);
    expect(read('features/admin-placeholders/PlaceholdersAdminPanel.tsx')).toMatch(/<Typography\.Text>\{t\(placeholder\.description \?\? .{2}\)\}<\/Typography\.Text>/);
  });

  test('the agents table keeps a Status column (Enabled or Disabled)', () => {
    const source = read('features/admin-agents/AgentListPanel.tsx');
    expect(source).toMatch(/header: t\('Status'\)/);
    expect(source).toMatch(/agent\.isEnabled \? 'Enabled' : 'Disabled'/);
  });

  test('dates in table cells are on two lines and the pricing table keeps rarely used prices in an expandable row', () => {
    const cell = declarations('.lari-datetime-cell');
    expect(cell['flex-direction']).toBe('column');
    expect(cell['white-space']).toBe('nowrap');
    const pricing = read('features/admin-pricing/PricingPanel.tsx');
    expect(pricing).toMatch(/expandedRow=\{details\}/);
    expect(pricing).not.toMatch(/header: 'Cache write/);
  });
});

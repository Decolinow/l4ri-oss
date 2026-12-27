import { expect, test } from 'vitest';
import fs from 'node:fs';
import path from 'node:path';
import { readAppStyles } from '../../../appStyles.mjs';

const read = (file: string) => fs.readFileSync(path.resolve(process.cwd(), file), 'utf8');

test('the agent dialog notes are the shared quiet callout, not a block of their own', () => {
  const css = readAppStyles('dist');
  // The note has one heading line (bold, on its own line) and the text under it.
  expect(css).toMatch(/\.lari-alert--note \.lari-alert__heading\s*\{[^}]*display:\s*block/);
  expect(css).not.toMatch(/\.agent-hierarchy-note\b/);
  expect(css).not.toMatch(/\.budget-policy-note\b/);
});

test('every note in the agent and budget dialogs goes through LariAlert with the note tone', () => {
  const agents = ['AgentsTab', 'AgentIdentityGroup', 'AgentModelGroup', 'AgentToolsGroup', 'AgentKnowledgeGroup', 'AgentDelegationGroup', 'AgentGovernanceGroup']
    .map((name) => read(`dist/features/admin-agents/${name}.js`)).join('\n');
  expect(agents).not.toContain('agent-hierarchy-note');
  // The agent dialog has one summary (hierarchy, host or module origin) at the top, not a stack of banners.
  expect((agents.match(/tone: "note"/g) ?? []).length).toBe(0);
  expect(agents).toContain('AgentEditorSummary');
  const budgets = read('dist/features/admin-budgets/BudgetsTab.js');
  expect(budgets).not.toContain('budget-policy-note');
  expect(budgets).toMatch(/tone: "note"/);
});

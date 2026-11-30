import React from 'react';
import { render, screen } from '@testing-library/react';
import { describe, expect, test } from 'vitest';
import { AgentHierarchyTree } from '../../../../dist/features/admin-agents/AgentHierarchyTree.js';
import { declarations } from '../../design-system/theme/cssRules';

const longDescription = 'Built-in orchestrator that routes every request to the most suitable agent, keeps the conversation context, '
  + 'applies the tenant policies and explains its delegation decisions in plain language for operators and auditors alike.';

const agents = [{
  id: 'default',
  name: 'DefaultAgent',
  description: longDescription,
  hierarchyRole: 'RootOrchestrator',
  childAgentIds: [],
  parentAgentIds: [],
}] as never[];

describe('agent topology rows', () => {
  test('a long description is clipped to one line and kept in full as a tooltip', () => {
    render(<AgentHierarchyTree agents={agents} onSelect={() => undefined} />);

    const description = screen.getByText(longDescription);
    expect(description).toHaveAttribute('title', longDescription);
    expect(description).toHaveClass('agent-hierarchy-node__line');
    expect(screen.getByText('DefaultAgent').closest('.agent-hierarchy-node__line')).toHaveAttribute('title', 'DefaultAgent');
  });

  test('the row shrinks and ellipsizes instead of widening the page', () => {
    const line = declarations('.agent-hierarchy-node__line');
    expect(line.overflow).toBe('hidden');
    expect(line['text-overflow']).toBe('ellipsis');
    expect(line['white-space']).toBe('nowrap');
    expect(declarations('.agent-hierarchy-node__text')['min-width']).toBe('0');
    expect(declarations('.agent-hierarchy-node__row')['min-width']).toBe('0');
    expect(declarations('.agent-hierarchy-node')['min-width']).toBe('0');
    expect(declarations('.agent-hierarchy-tree .ant-tree-node-content-wrapper')['min-width']).toBe('0');
  });

  test('first-level agents of the root orchestrator are listed once, under it, and the root comes first', () => {
    const tree = [
      { id: 'a', name: 'Returns triage', hierarchyRole: 'FirstLevel', childAgentIds: [], parentAgentIds: [] },
      { id: 'root', name: 'DefaultAgent', hierarchyRole: 'RootOrchestrator', childAgentIds: ['a'], parentAgentIds: [] },
    ] as never[];
    render(<AgentHierarchyTree agents={tree} onSelect={() => undefined} />);

    expect(screen.getAllByText('Returns triage')).toHaveLength(1);
    const titles = [...document.querySelectorAll('.agent-hierarchy-node__line')].map((node) => node.textContent);
    expect(titles.indexOf('DefaultAgent')).toBeLessThan(titles.indexOf('Returns triage'));
  });
});

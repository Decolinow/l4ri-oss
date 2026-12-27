import React from 'react';
import { render, screen } from '@testing-library/react';
import { describe, expect, it } from 'vitest';
import { pluralWord } from '../../../dist/utils/formatting.js';
import { RagSourcesView } from '../../../dist/features/chat/RagSourcesView.js';
import { describeAuditDetail } from '../../../dist/features/admin-security-audit/auditDetail.js';

describe('pluralWord', () => {
  it('uses the singular for exactly one and the plural for every other count, zero included', () => {
    expect(pluralWord(1, 'tool')).toBe('tool');
    expect(pluralWord(0, 'tool')).toBe('tools');
    expect(pluralWord(2, 'tool')).toBe('tools');
    expect(pluralWord(1, 'entity', 'entities')).toBe('entity');
    expect(pluralWord(3, 'entity', 'entities')).toBe('entities');
  });
});

describe('counters name one thing in the singular', () => {
  it('the sources consulted card says "1 source consulted"', () => {
    render(<RagSourcesView sources={[{ documentId: 'd1', title: 'Guide' }]} />);
    expect(screen.getByText('1 source consulted')).toBeInTheDocument();
  });

  it('an audit array of objects reads "1 item"', () => {
    const valueOf = (detail: string) => {
      const view = describeAuditDetail(detail);
      return view.kind === 'fields' ? view.fields[0].value : view.kind;
    };
    expect(valueOf('{"targets":[{"a":1}]}')).toBe('1 item');
    expect(valueOf('{"targets":[{"a":1},{"b":2}]}')).toBe('2 items');
  });
});

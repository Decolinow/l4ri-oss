import { describe, expect, test, vi } from 'vitest';
import React from 'react';
import { render, screen } from '@testing-library/react';
import { LariExpandableCard } from '../../../../dist/design-system/components/LariExpandableCard.js';
import { LariApprovalWorkflow } from '../../../../dist/design-system/components/LariApprovalWorkflow.js';
import { ToolCallView } from '../../../../dist/features/chat/ToolCallView.js';

const tagOf = (text: string) => screen.getByText(text).closest('.ant-tag') as HTMLElement;

describe('LariExpandableCard status and badge', () => {
  test('groups the title, subtitle, and status with the responsive header classes', () => {
    const { container } = render(
      <LariExpandableCard title="Advanced" subtitle="Rarely changed" status="Beta">Body</LariExpandableCard>,
    );

    expect(container.querySelector('.lari-expandable-card__header')).not.toBeNull();
    expect(container.querySelector('.lari-expandable-card__identity')).toHaveTextContent('Advanced Rarely changed');
    expect(tagOf('Beta')).toBeInTheDocument();
  });

  test('a string status is a coloured, humanized status tag', () => {
    render(<LariExpandableCard title="Agent" status="NotDiscovered">Body</LariExpandableCard>);
    expect(tagOf('Not discovered').className).not.toMatch(/ant-tag-(success|processing|warning|error)/);
  });

  test('a known status takes its tone', () => {
    render(<LariExpandableCard title="Agent" status="failed">Body</LariExpandableCard>);
    expect(tagOf('Failed')).toHaveClass('ant-tag-error');
  });

  test('a numeric badge is a capped count', () => {
    render(<LariExpandableCard title="Agent" badge={120}>Body</LariExpandableCard>);
    expect(screen.getByText('99+')).toHaveAttribute('title', '120');
  });

  test('a text badge stays a neutral tag and an element status is rendered as given', () => {
    render(<LariExpandableCard title="Agent" badge="3 tools" status={<em>custom</em>}>Body</LariExpandableCard>);
    expect(screen.getByText('3 tools').closest('.ant-tag')).not.toBeNull();
    expect(screen.getByText('custom')).toBeInTheDocument();
  });
});

describe('LariApprovalWorkflow status', () => {
  test.each([
    [{}, 'Pending review', 'ant-tag-warning'],
    [{ approved: true }, 'Approved', 'ant-tag-processing'],
    [{ approved: true, completed: true }, 'Published', 'ant-tag-success'],
  ])('%j shows %s as %s', (props, status, expectedClass) => {
    render(<LariApprovalWorkflow status={status} {...props} />);
    expect(tagOf(status)).toHaveClass(expectedClass);
  });
});

describe('ToolCallView status', () => {
  const tool = (status: string) => ({
    id: 't1',
    toolName: 'search_documents',
    arguments: '{}',
    status,
  }) as never;

  test.each([
    ['completed', 'Completed', 'ant-tag-success'],
    ['failed', 'Failed', 'ant-tag-error'],
    ['pending_approval', 'Awaiting approval', 'ant-tag-warning'],
    ['executing', 'Running', 'ant-tag-processing'],
  ])('%s is shown as %s with %s', (status, label, expectedClass) => {
    render(<ToolCallView tool={tool(status)} onApprove={vi.fn()} />);
    expect(tagOf(label)).toHaveClass(expectedClass);
  });
});

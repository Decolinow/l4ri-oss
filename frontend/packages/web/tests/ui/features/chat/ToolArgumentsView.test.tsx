import React from 'react';
import { render, screen, within } from '@testing-library/react';
import { describe, expect, it } from 'vitest';
import { ToolArgumentsView } from '../../../../dist/features/tool-arguments/ToolArgumentsView.js';
import { ToolCallView } from '../../../../dist/features/chat/ToolCallView.js';
import { describeCutPath, readToolArguments } from '../../../../dist/features/tool-arguments/toolArguments.js';

describe('ToolArgumentsView', () => {
  it('shows every argument as a labelled row, a nested object as a card and a list as bullets', () => {
    const { container } = render(
      <ToolArgumentsView arguments={{ recipientEmail: 'ada@example.com', options: { sendCopy: true, retries: 3 }, tags: ['a', 'b'], note: null }} />,
    );
    const labels = Array.from((container.querySelector('.lari-tool-args__fields') as HTMLElement).querySelectorAll(':scope > .lari-tool-args__field > dt')).map((node) => node.textContent);
    expect(labels).toEqual(['Recipient email', 'Options', 'Tags', 'Note']);
    expect(screen.getByText('ada@example.com')).toBeInTheDocument();
    expect(container.querySelector('.lari-tool-args__card')).not.toBeNull();
    expect(screen.getByText('Yes')).toBeInTheDocument();
    expect(Array.from(container.querySelectorAll('ul li')).map((node) => node.textContent)).toEqual(['a', 'b']);
  });

  it('writes a hidden value in words and never shows the mark', () => {
    render(<ToolArgumentsView arguments={{ apiKey: '***', name: 'x' }} />);
    expect(screen.getByText('Hidden for safety')).toBeInTheDocument();
    expect(screen.queryByText('***')).toBeNull();
  });

  it('shows a long text in full', () => {
    const long = `${'word '.repeat(80)}end`;
    render(<ToolArgumentsView arguments={{ body: long }} />);
    expect(screen.getByText(long)).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: /Show more/ })).toBeNull();
  });

  it('says that part of the content was cut and lists the cut paths', () => {
    render(
      <ToolArgumentsView
        arguments={{ sections: [{ instruction: 'start…[truncated]' }] }}
        truncated
        truncatedFields={['sections[0].instruction']}
      />,
    );
    expect(screen.getByText('Part of this content was cut')).toBeInTheDocument();
    expect(screen.getByText(/Cut: Sections › item 1 › Instruction/)).toBeInTheDocument();
    expect(screen.getByText('The rest is not shown.')).toBeInTheDocument();
    expect(screen.queryByText(/…\[truncated\]/)).toBeNull();
  });

  it('falls back to the summary line when the arguments are null, and says so when there is nothing', () => {
    const { rerender } = render(<ToolArgumentsView arguments={null} summary="to=ada, subject=Hello" />);
    expect(screen.getByText('to=ada, subject=Hello')).toBeInTheDocument();
    rerender(<ToolArgumentsView arguments={null} />);
    expect(screen.getByText('No arguments')).toBeInTheDocument();
  });

  it('gives each text the name the host knows, including the texts of a list', () => {
    render(
      <ToolArgumentsView
        arguments={{ brandId: 'b-1', audienceIds: ['b-1', 'x-2'] }}
        nameValue={(_key, value) => (value === 'b-1' ? 'Acme' : undefined)}
      />,
    );
    expect(screen.getAllByText('Acme')).toHaveLength(2);
    expect(screen.getByText('x-2')).toBeInTheDocument();
  });
});

describe('arguments as a person decides on them', () => {
  it('reads JSON text as rows and keeps a bare id out of the list', () => {
    const { container } = render(
      <ToolArgumentsView arguments={{ brandId: '01a28e01-61fd-7feb-882d-fcd2fbd0f79e', sectionsJson: '[{"name":"caption","instruction":"Short"}]' }} />,
    );
    const rows = container.querySelector('.lari-tool-args__fields') as HTMLElement;
    expect(within(rows).getByText('caption')).toBeInTheDocument();
    expect(within(rows).queryByText(/\{|01a28e01/)).toBeNull();
    expect(screen.getByText('Identifiers')).toBeInTheDocument();
  });
});

describe('readToolArguments', () => {
  it('reads the three fields and treats anything of another shape as absent', () => {
    expect(readToolArguments({ arguments: { a: 1 }, argumentsTruncatedFields: ['a', ' ', 3] })).toEqual({ values: { a: 1 }, truncated: true, cutPaths: ['a'] });
    expect(readToolArguments({ arguments: '{"a":1}' }).values).toEqual({ a: 1 });
    expect(readToolArguments(null)).toEqual({ values: null, truncated: false, cutPaths: [] });
    expect(describeCutPath('a[2].b_c')).toBe('A › item 3 › B c');
  });
});

describe('ToolCallView with a pending approval that carries the new fields', () => {
  const pending = (overrides: Record<string, unknown> = {}) => ({
    id: 'call-1',
    toolName: 'send_email',
    arguments: JSON.stringify({ to: 'ada@example.com', body: 'Hello…[truncated]' }),
    sequence: 1,
    status: 'pending_approval' as const,
    argumentsTruncated: true,
    argumentsTruncatedFields: ['body'],
    ...overrides,
  });

  it('shows the cut notice and the readable rows', () => {
    const { container } = render(<ToolCallView tool={pending()} onApprove={() => undefined} />);
    expect(screen.getByText('Part of this content was cut')).toBeInTheDocument();
    expect(within(container.querySelector('.lari-tool-args__fields') as HTMLElement).getByText('ada@example.com')).toBeInTheDocument();
  });

  it('shows the summary line when the call shares no arguments', () => {
    render(<ToolCallView tool={pending({ arguments: '{}', argumentsTruncated: false, argumentsTruncatedFields: undefined, argumentsSummary: 'to=ada@example.com' })} onApprove={() => undefined} />);
    expect(screen.getByText('to=ada@example.com')).toBeInTheDocument();
    expect(screen.queryByText('No parameters')).toBeNull();
  });
});

describe('ToolArgumentsView money and dates', () => {
  it('writes an amount with decimals, a plain date as a day and keeps a file id with the identifiers', () => {
    render(<ToolArgumentsView arguments={{ currentAmount: 312.4, dueDate: '2027-01-10', fileId: '01a2ac02c55b70b887f2a2516598636f' }} />);

    expect(screen.getByText('312.40')).toBeInTheDocument();
    expect(screen.getByText('Jan 10, 2027')).toBeInTheDocument();
    expect(screen.getByText('Identifiers')).toBeInTheDocument();
  });
});

describe('prefixed ids', () => {
  it('keeps a draft id under Identifiers instead of beside the content', () => {
    const id = `svd_${'0a'.repeat(16)}`;
    const { container } = render(<ToolArgumentsView arguments={{ draftId: id }} />);
    expect(container.querySelector('.lari-tool-args__fields')?.textContent).toBe('');
    expect(screen.getByText('Identifiers')).toBeInTheDocument();
  });
});

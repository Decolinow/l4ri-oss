import React from 'react';
import { render, screen } from '@testing-library/react';
import { describe, expect, it } from 'vitest';
import { formatToolResultForDisplay } from '../../../../dist/features/chat/formatToolResult.js';
import { ToolCallView } from '../../../../dist/features/chat/ToolCallView.js';

describe('formatToolResultForDisplay', () => {
  it('pretty-prints a JSON object', () => {
    expect(formatToolResultForDisplay('{"echo":"hi","n":1}')).toBe('{\n  "echo": "hi",\n  "n": 1\n}');
  });

  it('unwraps a double-encoded JSON string', () => {
    expect(formatToolResultForDisplay(JSON.stringify('{"echo":"hi"}'))).toBe('{\n  "echo": "hi"\n}');
  });

  it('decodes literal unicode escapes and pretty-prints the JSON they reveal', () => {
    expect(formatToolResultForDisplay('{\\u0022echo\\u0022:\\u0022hi\\u0022}')).toBe('{\n  "echo": "hi"\n}');
  });

  it('decodes literal unicode escapes in plain text', () => {
    expect(formatToolResultForDisplay('said \\u0022hi\\u0022')).toBe('said "hi"');
  });

  it('leaves ordinary text and empty results as they are', () => {
    expect(formatToolResultForDisplay('plain result')).toBe('plain result');
    expect(formatToolResultForDisplay('42')).toBe('42');
    expect(formatToolResultForDisplay('')).toBe('');
  });
});

describe('ToolCallView result', () => {
  it('shows a JSON result unescaped and pretty-printed without touching the tool data', () => {
    const raw = '{\\u0022echo\\u0022:\\u0022hi\\u0022}';
    const tool = { id: 't1', toolName: 'local-echo', arguments: '{}', sequence: 1, status: 'completed' as const, result: raw };
    const { container } = render(<ToolCallView tool={tool} defaultOpen />);

    const result = container.querySelector('.code-block--result pre') as HTMLElement;
    expect(result.textContent).toBe('{\n  "echo": "hi"\n}');
    expect(screen.queryByText(/\\u0022/)).toBeNull();
    expect(tool.result).toBe(raw);
  });
});

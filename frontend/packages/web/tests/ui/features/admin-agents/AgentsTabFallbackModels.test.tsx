import React, { useState } from 'react';
import { configure, fireEvent, render, screen, within } from '@testing-library/react';
import { describe, it, expect, vi } from 'vitest';
import { AgentFallbackModels } from '../../../../dist/features/admin-agents/FallbackModelsEditor.js';
import {
  buildFallbackModelFields,
  validateFallbackModels,
} from '../../../../dist/features/admin-agents/agentFallbackModels.js';

vi.setConfig({ testTimeout: 60000 });
configure({ asyncUtilTimeout: 10000 });

const providers = [
  { name: 'openrouter', models: [{ id: 'a/one', name: 'One', supportedParameters: [] }, { id: 'a/two', name: 'Two', supportedParameters: [] }] },
  { name: 'anthropic', models: [{ id: 'claude-x', name: 'Claude X', supportedParameters: [] }] },
];
const primary = { chatClientName: 'openrouter', modelId: 'a/one' };

function Harness({ initial = [], failure = null }: { initial?: Array<{ modelId: string; chatClientName: string }>; failure?: { error: unknown; retry: () => void } | null }) {
  const [rows, setRows] = useState(initial);
  return (
    <>
      <AgentFallbackModels value={rows} onChange={setRows} providers={providers as never} primary={primary} catalogFailure={failure} />
      <output data-testid="rows">{JSON.stringify(rows)}</output>
    </>
  );
}

const rows = () => JSON.parse(screen.getByTestId('rows').textContent ?? '[]');

describe('AgentFallbackModels', () => {
  it('is off by default and warns that the cost follows the model that answers', () => {
    render(<Harness />);
    expect(screen.getByText('Reserve models')).toBeTruthy();
    expect(screen.getByText(/The cost follows the model that answers/)).toBeTruthy();
    expect(screen.getByText(/No reserve models/)).toBeTruthy();
    expect(rows()).toEqual([]);
  });

  it('adds up to three rows and then disables the add button', () => {
    render(<Harness />);
    const add = screen.getByRole('button', { name: /Add reserve model/ });
    fireEvent.click(add);
    fireEvent.click(add);
    fireEvent.click(add);
    expect(rows()).toHaveLength(3);
    expect((screen.getByRole('button', { name: /Add reserve model/ }) as HTMLButtonElement).disabled).toBe(true);
    expect(screen.getByText(/At most 3 reserve models/)).toBeTruthy();
  });

  it('reorders and removes rows', () => {
    render(<Harness initial={[{ modelId: 'a/two', chatClientName: '' }, { modelId: 'claude-x', chatClientName: 'anthropic' }]} />);
    fireEvent.click(screen.getByRole('button', { name: 'Move reserve model 2 up' }));
    expect(rows().map((row: { modelId: string }) => row.modelId)).toEqual(['claude-x', 'a/two']);
    expect((screen.getByRole('button', { name: 'Move reserve model 1 up' }) as HTMLButtonElement).disabled).toBe(true);
    fireEvent.click(screen.getByRole('button', { name: 'Remove reserve model 1' }));
    expect(rows()).toEqual([{ modelId: 'a/two', chatClientName: '' }]);
  });

  it('shows the repeat of the main model as a problem', () => {
    render(<Harness initial={[{ modelId: 'a/one', chatClientName: '' }]} />);
    expect(within(screen.getByRole('alert')).getByText(/repeats the main model/)).toBeTruthy();
  });

  it('shows a catalog failure with a retry instead of the rows', () => {
    const retry = vi.fn();
    render(<Harness failure={{ error: new Error('boom'), retry }} />);
    expect(screen.queryByRole('button', { name: /Add reserve model/ })).toBeNull();
    fireEvent.click(screen.getByRole('button', { name: /Retry/ }));
    expect(retry).toHaveBeenCalled();
  });
});

describe('fallback model helpers', () => {
  it('validates empty rows and repeats, ignoring case and the agent provider', () => {
    expect(validateFallbackModels([], primary)).toBeNull();
    expect(validateFallbackModels([{ modelId: ' ', chatClientName: '' }], primary)).toMatch(/Choose a model/);
    expect(validateFallbackModels([{ modelId: 'A/ONE', chatClientName: 'OpenRouter' }], primary)).toMatch(/repeats/);
    expect(validateFallbackModels([{ modelId: 'a/one', chatClientName: 'anthropic' }], primary)).toBeNull();
    expect(validateFallbackModels([{ modelId: 'a/two', chatClientName: '' }, { modelId: 'a/two', chatClientName: 'openrouter' }], primary)).toMatch(/repeats/);
  });

  it('always sends the full list for a native agent, and clears it only when a CLI agent stored one', () => {
    expect(buildFallbackModelFields([], undefined, false)).toEqual({ fallbackModels: [] });
    expect(buildFallbackModelFields([{ modelId: ' a/two ', chatClientName: '' }], undefined, false))
      .toEqual({ fallbackModels: [{ modelId: 'a/two', chatClientName: '' }] });
    expect(buildFallbackModelFields([{ modelId: 'a', chatClientName: '' }], undefined, true)).toEqual({});
    expect(buildFallbackModelFields([], { fallbackModels: [{ modelId: 'a', chatClientName: '' }] } as never, true))
      .toEqual({ fallbackModels: [] });
  });
});

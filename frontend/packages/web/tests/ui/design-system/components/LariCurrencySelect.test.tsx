import React, { useState } from 'react';
import { describe, expect, it } from 'vitest';
import { fireEvent, render, screen } from '@testing-library/react';
import { LariCurrencySelect, LARI_CURRENCY_CODES } from '../../../../dist/design-system/components/LariCurrencySelect.js';
import { ChatClientSelect, chatClientOptions } from '../../../../dist/features/admin/ChatClientSelect.js';
import { jsonObjectError } from '../../../../dist/utils/jsonText.js';
import { HybridSearchConfigFields } from '../../../../dist/features/admin-rag/HybridSearchConfigFields.js';
import { defaultHybridSearchConfig } from '../../../../dist/types/index.js';
import type { ModuleStatus } from '../../../../dist/types/index.js';

async function pick(label: string) {
  await screen.findByRole('option', { name: label });
  const item = Array.from(document.querySelectorAll('.ant-select-item-option'))
    .find((node) => node.getAttribute('title') === label || node.textContent === label);
  if (!item) throw new Error(`No selectable item '${label}'`);
  fireEvent.click(item);
}

describe('LariCurrencySelect', () => {
  function Harness({ initial, seen }: { initial: string; seen: string[] }) {
    const [value, setValue] = useState(initial);
    return <LariCurrencySelect aria-label="Currency" value={value} onChange={(next) => { seen.push(next); setValue(next); }} />;
  }

  it('offers the ISO codes instead of free text', async () => {
    const seen: string[] = [];
    render(<Harness initial="USD" seen={seen} />);

    expect(screen.queryByRole('textbox')).not.toBeInTheDocument();
    fireEvent.mouseDown(screen.getByRole('combobox', { name: 'Currency' }));
    await pick('EUR');
    expect(seen).toEqual(['EUR']);
    expect(LARI_CURRENCY_CODES).toContain('BRL');
  });

  it('keeps a stored code that is not on the list selectable', async () => {
    render(<Harness initial="SEK" seen={[]} />);

    fireEvent.mouseDown(screen.getByRole('combobox', { name: 'Currency' }));
    expect(await screen.findByRole('option', { name: 'SEK' })).toBeInTheDocument();
  });
});

describe('ChatClientSelect', () => {
  const module = (name: string, displayName: string, category: ModuleStatus['category'], isEnabled: boolean): ModuleStatus => ({
    name, displayName, category, description: null, requiredCategory: null, isCore: false, isEnabled, updatedAt: '', updatedBy: '',
  });

  it('lists only the enabled model providers', () => {
    expect(chatClientOptions([
      module('anthropic', 'Anthropic', 'ModelProvider', true),
      module('openrouter', 'OpenRouter', 'ModelProvider', false),
      module('qdrant', 'Qdrant', 'VectorStorage', true),
    ])).toEqual([{ value: 'anthropic', label: 'Anthropic' }]);
    expect(chatClientOptions(undefined)).toBeUndefined();
  });

  it('is a select of providers and degrades to text when the list is unknown', async () => {
    const seen: Array<string | null> = [];
    const { rerender } = render(
      <ChatClientSelect aria-label="Rerank model" value={null} options={[{ value: 'anthropic', label: 'Anthropic' }]} placeholder="e.g. openai" onChange={(v) => seen.push(v)} />,
    );
    fireEvent.mouseDown(screen.getByRole('combobox', { name: 'Rerank model' }));
    await pick('Anthropic');
    expect(seen).toEqual(['anthropic']);

    rerender(<ChatClientSelect aria-label="Rerank model" value={null} options={undefined} placeholder="e.g. openai" onChange={(v) => seen.push(v)} />);
    fireEvent.change(screen.getByPlaceholderText('e.g. openai'), { target: { value: 'custom' } });
    expect(seen).toEqual(['anthropic', 'custom']);
  });

  it('is used for the rerank model of a hybrid search configuration', async () => {
    const changes: unknown[] = [];
    render(
      <HybridSearchConfigFields
        value={{ ...defaultHybridSearchConfig, rerankerEnabled: true, rerankerKind: 'ChatModel' }}
        chatClients={[{ value: 'anthropic', label: 'Anthropic' }]}
        onChange={(patch) => changes.push(patch)}
      />,
    );

    fireEvent.mouseDown(screen.getByRole('combobox', { name: 'Rerank model' }));
    await pick('Anthropic');
    expect(changes).toContainEqual({ rerankModelId: 'anthropic' });
  });
});

describe('jsonObjectError', () => {
  it('accepts empty text and objects, and reports anything else', () => {
    expect(jsonObjectError('', 'Arguments')).toBeNull();
    expect(jsonObjectError('{"a":1}', 'Arguments')).toBeNull();
    expect(jsonObjectError('{', 'Arguments')).toBe('Arguments must be valid JSON.');
    expect(jsonObjectError('[]', 'Arguments')).toBe('Arguments must be a JSON object.');
    expect(jsonObjectError('null', 'Arguments')).toBe('Arguments must be a JSON object.');
  });
});

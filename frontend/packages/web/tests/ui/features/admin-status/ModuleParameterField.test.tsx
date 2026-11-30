import React, { useState } from 'react';
import { describe, expect, it } from 'vitest';
import { fireEvent, render, screen } from '@testing-library/react';
import {
  ModuleParameterField,
  validateModuleParameter,
  type ModelOptionsState,
} from '../../../../dist/features/admin-status/ModuleParameterField.js';
import type { ModuleParameterDefinition } from '../../../../dist/types/index.js';

function parameter(overrides: Partial<ModuleParameterDefinition>): ModuleParameterDefinition {
  return {
    name: 'Setting',
    displayName: 'Setting',
    description: null,
    isRequired: false,
    isSecret: false,
    defaultValue: null,
    value: null,
    updatedAt: null,
    updatedBy: null,
    isHostPinned: false,
    ...overrides,
  };
}

/** antd renders a hidden accessible option and a clickable item; the item is what a user clicks. */
async function pickOption(label: string) {
  await screen.findByRole('option', { name: label });
  const item = Array.from(document.querySelectorAll('.ant-select-item-option'))
    .find((node) => node.getAttribute('title') === label || node.textContent === label);
  if (!item) throw new Error(`No selectable item '${label}'`);
  fireEvent.click(item);
}

function Harness({
  definition,
  initial = '',
  modelOptions,
  onValue,
}: {
  definition: ModuleParameterDefinition;
  initial?: string;
  modelOptions?: ModelOptionsState;
  onValue?: (value: string) => void;
}) {
  const [value, setValue] = useState(initial);
  return (
    <ModuleParameterField
      parameter={definition}
      inputId="field"
      value={value}
      modelOptions={modelOptions}
      onChange={(next) => {
        setValue(next);
        onValue?.(next);
      }}
    />
  );
}

describe('ModuleParameterField', () => {
  it('renders a boolean as a switch and writes true or false', () => {
    const seen: string[] = [];
    render(<Harness definition={parameter({ displayName: 'Prompt caching', type: 'bool', defaultValue: 'false' })} onValue={(v) => seen.push(v)} />);

    const toggle = screen.getByRole('switch', { name: 'Prompt caching' });
    expect(toggle).toHaveAttribute('aria-checked', 'false');
    fireEvent.click(toggle);
    expect(toggle).toHaveAttribute('aria-checked', 'true');
    expect(seen).toEqual(['true']);
    expect(screen.queryByRole('textbox')).not.toBeInTheDocument();
  });

  it('renders fixed choices as a select', async () => {
    const seen: string[] = [];
    render(
      <Harness
        definition={parameter({
          displayName: 'Cache TTL',
          type: 'enum',
          allowedValues: [{ value: '5m', label: '5m' }, { value: '1h', label: '1h' }],
        })}
        onValue={(v) => seen.push(v)}
      />,
    );

    fireEvent.mouseDown(screen.getByRole('combobox', { name: 'Cache TTL' }));
    await pickOption('1h');
    expect(seen).toEqual(['1h']);
    expect(screen.queryByRole('textbox')).not.toBeInTheDocument();
  });

  it('renders a number as a numeric input with its unit and range', () => {
    render(<Harness definition={parameter({ displayName: 'Max retries', type: 'int', min: 0, max: 5, unit: 'attempts' })} initial="2" />);

    const input = screen.getByRole('spinbutton', { name: 'Max retries' });
    expect(input).toHaveAttribute('aria-valuemin', '0');
    expect(input).toHaveAttribute('aria-valuemax', '5');
    expect(input).toHaveValue('2');
    expect(screen.getByText('attempts')).toBeInTheDocument();
  });

  it('validates numbers, urls and choices against the declared metadata', () => {
    const count = parameter({ displayName: 'Max retries', type: 'int', min: 0, max: 5 });
    expect(validateModuleParameter(count, '3')).toBeNull();
    expect(validateModuleParameter(count, '6')).toMatch(/at most 5/);
    expect(validateModuleParameter(count, '1.5')).toMatch(/whole number/);
    expect(validateModuleParameter(count, '')).toBeNull();

    expect(validateModuleParameter(parameter({ displayName: 'Enabled', type: 'bool' }), 'True')).toBeNull();
    // A type the descriptor did not declare is only a hint: nothing is rejected.
    expect(validateModuleParameter(parameter({ displayName: 'Base URL', type: 'url', typeInferred: true }), 'broker.example.test:9092')).toBeNull();

    const url = parameter({ displayName: 'Base URL', type: 'url' });
    expect(validateModuleParameter(url, 'https://api.example.test/v1')).toBeNull();
    expect(validateModuleParameter(url, 'api.example.test')).toMatch(/absolute http or https URL/);

    const choice = parameter({ displayName: 'Mode', type: 'enum', allowedValues: [{ value: 'A', label: 'A' }] });
    expect(validateModuleParameter(choice, 'B')).toMatch(/one of: A/);
    expect(validateModuleParameter({ ...choice, allowCustomValue: true }, 'B')).toBeNull();
  });

  it('shows an invalid url inline', () => {
    render(<Harness definition={parameter({ displayName: 'Base URL', type: 'url' })} initial="not a url" />);

    expect(screen.getByRole('alert')).toHaveTextContent('Base URL must be an absolute http or https URL.');
  });

  it('renders a list as a tag input', () => {
    render(<Harness definition={parameter({ displayName: 'Allowed hosts', type: 'list' })} initial="a.example.test, b.example.test" />);

    expect(screen.getByText('a.example.test')).toBeInTheDocument();
    expect(screen.getByText('b.example.test')).toBeInTheDocument();
  });

  it('masks a secret', () => {
    const { container } = render(<Harness definition={parameter({ displayName: 'API Key', isSecret: true, type: 'secret' })} />);

    expect((container.querySelector('#field') as HTMLInputElement).type).toBe('password');
  });

  describe('model catalog', () => {
    const model = parameter({
      displayName: 'Default model',
      type: 'enum',
      optionsSource: 'model-catalog',
      allowCustomValue: true,
    });
    const ready: ModelOptionsState = {
      status: 'ready',
      models: [
        { id: 'claude-sonnet-x', name: 'Claude Sonnet X' },
        { id: 'claude-haiku-x', name: 'Claude Haiku X' },
      ],
    };

    it('offers the provider models as options and stores the chosen id', async () => {
      const seen: string[] = [];
      render(<Harness definition={model} modelOptions={ready} onValue={(v) => seen.push(v)} />);

      fireEvent.mouseDown(screen.getByRole('combobox', { name: 'Default model' }));
      expect(await screen.findByRole('option', { name: 'Claude Haiku X (claude-haiku-x)' })).toBeInTheDocument();
      await pickOption('Claude Sonnet X (claude-sonnet-x)');
      expect(seen).toEqual(['claude-sonnet-x']);
    });

    it('lets the user enter a custom model id', async () => {
      const seen: string[] = [];
      render(<Harness definition={model} modelOptions={ready} onValue={(v) => seen.push(v)} />);

      fireEvent.mouseDown(screen.getByRole('combobox', { name: 'Default model' }));
      await pickOption('Custom model id…');
      fireEvent.change(await screen.findByLabelText('Default model (custom model id)'), { target: { value: 'my-gateway-model' } });
      expect(seen).toEqual(['my-gateway-model']);
    });

    it('opens in custom mode when the stored id is not in the catalog', () => {
      render(<Harness definition={model} modelOptions={ready} initial="retired-model" />);

      expect(screen.getByLabelText('Default model (custom model id)')).toHaveValue('retired-model');
    });

    it('falls back to free text with a hint when the catalog is unavailable', () => {
      const seen: string[] = [];
      render(<Harness definition={model} modelOptions={{ status: 'unavailable' }} onValue={(v) => seen.push(v)} />);

      fireEvent.change(screen.getByRole('textbox', { name: 'Default model' }), { target: { value: 'typed-model' } });
      expect(seen).toEqual(['typed-model']);
      expect(screen.getByText(/model list is not available yet/i)).toBeInTheDocument();
    });
  });
});

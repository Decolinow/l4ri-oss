import React from 'react';
import { describe, expect, it } from 'vitest';
import { fireEvent, render, screen, within } from '@testing-library/react';
import {
  ModuleConfigureForm,
  describeMissingParameters,
  moduleParameterLabel,
  splitModuleParameters,
} from '../../../../dist/features/admin-status/ModuleConfigureForm.js';
import { moduleParameterChange } from '../../../../dist/features/admin-status/ModuleParameterField.js';
import type { ModuleParameterDefinition, ModuleStatus } from '../../../../dist/types/index.js';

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

const module: ModuleStatus = {
  name: 'aws-s3',
  displayName: 'Amazon S3',
  category: 'Storage',
  requiredCategory: null,
  isCore: false,
  description: null,
  isEnabled: true,
  updatedAt: null,
  updatedBy: null,
  hostConfigurationKey: 'Modules:aws-s3',
};

describe('module setting labels', () => {
  it('names a missing field in words, never as the raw field name', () => {
    expect(moduleParameterLabel('ApiKey')).toBe('API key');
    expect(describeMissingParameters(['ApiKey'])).toBe('API key missing');
    expect(describeMissingParameters(['ApiKey', 'BaseUrl'])).toBe('API key and Base URL missing');
    expect(describeMissingParameters(['ApiKey', 'BaseUrl', 'Model'])).toBe('3 settings missing');
    expect(describeMissingParameters([])).toBe('');
  });
});

describe('splitModuleParameters', () => {
  it('keeps required, secret, host-owned and model settings visible and moves the rest to advanced', () => {
    const required = parameter({ name: 'A', isRequired: true });
    const secret = parameter({ name: 'B', isSecret: true });
    const pinned = parameter({ name: 'C', isHostPinned: true });
    const model = parameter({ name: 'D', optionsSource: 'model-catalog' });
    const optional = parameter({ name: 'E' });
    const { primary, advanced } = splitModuleParameters([required, optional, secret, pinned, model]);
    expect(primary).toEqual([required, secret, pinned, model]);
    expect(advanced).toEqual([optional]);
  });

  it('keeps the first three visible when nothing is required', () => {
    const all = ['A', 'B', 'C', 'D', 'E'].map((name) => parameter({ name }));
    const { primary, advanced } = splitModuleParameters(all);
    expect(primary).toHaveLength(3);
    expect(advanced).toHaveLength(2);
  });
});

describe('ModuleConfigureForm', () => {
  function renderForm(parameters: ModuleParameterDefinition[]) {
    return render(
      <ModuleConfigureForm
        module={module}
        parameters={parameters}
        values={Object.fromEntries(parameters.map((entry) => [entry.name, entry.value ?? '']))}
        onValueChange={() => undefined}
      />,
    );
  }

  it('puts the optional settings under a closed "Advanced settings (N)" disclosure', () => {
    renderForm([
      parameter({ name: 'Bucket', displayName: 'Bucket', isRequired: true }),
      parameter({ name: 'Timeout', displayName: 'Timeout', type: 'int' }),
      parameter({ name: 'Retries', displayName: 'Retries', type: 'int' }),
    ]);

    const summary = screen.getByText('Advanced settings (2)');
    const details = summary.closest('details') as HTMLDetailsElement;
    expect(details).not.toBeNull();
    expect(details.open).toBe(false);
    expect(within(details).getByLabelText('Timeout')).toBeInTheDocument();
    // The required setting is outside the disclosure.
    expect(details.contains(screen.getByLabelText('Bucket'))).toBe(false);
  });

  it('opens the disclosure by itself when an advanced value is invalid', () => {
    renderForm([
      parameter({ name: 'Bucket', displayName: 'Bucket', isRequired: true }),
      parameter({ name: 'Timeout', displayName: 'Timeout', type: 'int', value: 'abc' }),
    ]);
    expect((screen.getByText('Advanced settings (1)').closest('details') as HTMLDetailsElement).open).toBe(true);
  });

  it('says the host sentence once, gives a host-owned field one tag and no input, and keeps the key under technical details', () => {
    renderForm([
      parameter({ name: 'Bucket', displayName: 'Bucket', isRequired: true, isSecret: true, isHostPinned: true, value: 'operator-bucket' }),
      parameter({ name: 'Region', displayName: 'Region', isHostPinned: true, value: null }),
    ]);

    expect(screen.getAllByText(/managed by the server operator in server configuration/i)).toHaveLength(1);
    expect(screen.getAllByText('Server-managed')).toHaveLength(2);
    expect(screen.queryByText('Required')).not.toBeInTheDocument();
    expect(screen.queryByText('Secret')).not.toBeInTheDocument();
    expect(screen.getByLabelText('Bucket').tagName).toBe('OUTPUT');
    expect(screen.getByLabelText('Region')).toHaveTextContent('Not set');
    expect(screen.queryByRole('textbox')).not.toBeInTheDocument();
    expect(screen.getByText('Modules:aws-s3', { selector: 'code' }).closest('details')).not.toBeNull();
  });

  it('explains Server-managed once in a dialog that mixes owned and editable settings', () => {
    renderForm([
      parameter({ name: 'Bucket', displayName: 'Bucket', isHostPinned: true, value: 'operator-bucket' }),
      parameter({ name: 'Prefix', displayName: 'Prefix', isRequired: true }),
    ]);
    expect(screen.getAllByText(/Settings marked Server-managed are set in server configuration/)).toHaveLength(1);
    expect(screen.queryByText(/Set by server configuration/)).not.toBeInTheDocument();
  });
});

describe('a saved secret', () => {
  const key = parameter({ name: 'ApiKey', displayName: 'API key', isSecret: true, value: '****' });

  function Harness({ entry, onValue }: { entry: ModuleParameterDefinition; onValue: (value: string) => void }) {
    const [value, setValue] = React.useState(entry.value ?? '');
    return (
      <ModuleConfigureForm
        module={module}
        parameters={[entry]}
        values={{ [entry.name]: value }}
        onValueChange={(_name, next) => { setValue(next); onValue(next); }}
      />
    );
  }

  it('is said to be saved and is replaced in an empty field, never on top of the mask', () => {
    let draft = '****';
    render(<Harness entry={key} onValue={(value) => { draft = value; }} />);
    expect(screen.getByText('Saved (hidden)')).toBeInTheDocument();
    expect(screen.queryByDisplayValue('****')).not.toBeInTheDocument();
    expect(moduleParameterChange(key, draft)).toBeNull();

    fireEvent.click(screen.getByRole('button', { name: 'Replace API key' }));
    expect((screen.getByLabelText('API key') as HTMLInputElement).value).toBe('');
    // Left empty, the saved value stays.
    expect(moduleParameterChange(key, draft)).toBeNull();

    fireEvent.change(screen.getByLabelText('API key'), { target: { value: 'new-value' } });
    expect(moduleParameterChange(key, draft)).toBe('new-value');

    fireEvent.click(screen.getByRole('button', { name: 'Cancel' }));
    expect(moduleParameterChange(key, draft)).toBeNull();
  });

  it('is cleared only by Remove', () => {
    let draft = '****';
    render(<Harness entry={key} onValue={(value) => { draft = value; }} />);
    fireEvent.click(screen.getByRole('button', { name: 'Remove API key' }));
    expect(screen.getByText('Removed when you save')).toBeInTheDocument();
    expect(moduleParameterChange(key, draft)).toBe('');
  });
});

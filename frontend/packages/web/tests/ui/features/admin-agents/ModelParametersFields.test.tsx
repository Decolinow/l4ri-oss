import { fireEvent, render, screen } from '@testing-library/react';
import { test, expect, vi } from 'vitest';
import { ModelParametersFields } from '../../../../dist/features/admin-agents/ModelParametersFields.js';
import type { AgentProviderModel } from '../../../../dist/types/index.js';

const values = { temperature: null, topP: null, topK: null, maxOutputTokens: null };

test('reports a numeric patch for the edited field via InputNumber', () => {
  const onChange = vi.fn();
  render(<ModelParametersFields values={values} selectedModel={undefined} onChange={onChange} />);

  const inputs = screen.getAllByRole('spinbutton');
  fireEvent.change(inputs[0], { target: { value: '1.5' } });

  expect(onChange).toHaveBeenCalledWith({ temperature: 1.5 });
});

test('clears the field back to null', () => {
  const onChange = vi.fn();
  render(
    <ModelParametersFields
      values={{ ...values, temperature: 1.5 }}
      selectedModel={undefined}
      onChange={onChange}
    />,
  );

  const inputs = screen.getAllByRole('spinbutton');
  fireEvent.change(inputs[0], { target: { value: '' } });

  expect(onChange).toHaveBeenCalledWith({ temperature: null });
});

test('disables a field the selected model does not support', () => {
  const model = {
    supportedParameters: ['top_p'],
  } as unknown as AgentProviderModel;

  render(<ModelParametersFields values={values} selectedModel={model} onChange={() => undefined} />);

  const inputs = screen.getAllByRole('spinbutton');
  // Order matches render order: temperature, topP, topK, maxOutputTokens.
  expect(inputs[0]).toBeDisabled(); // temperature not supported
  expect(inputs[1]).not.toBeDisabled(); // top_p supported
  expect(inputs[2]).toBeDisabled(); // top_k not supported
});

test('lays the four parameters out in one four-column row with labels above the inputs', () => {
  const { container } = render(
    <ModelParametersFields values={{ ...values, temperature: 0.5 }} selectedModel={undefined} onChange={() => undefined} />,
  );

  const grid = container.querySelector('.lari-form-grid') as HTMLElement;
  expect(grid).toHaveClass('lari-form-grid--columns-4');
  for (const label of ['Temperature', 'Top P', 'Top K', 'Max tokens']) {
    expect(screen.getByLabelText(label)).toBeInTheDocument();
  }
  expect(screen.getByLabelText('Temperature')).toHaveValue('0.5');
});

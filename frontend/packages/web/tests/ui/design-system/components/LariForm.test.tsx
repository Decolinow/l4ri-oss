import { describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen } from '@testing-library/react';
import {
  LariFormCheckbox as FormCheckbox,
  LariFormInput as FormInput,
  LariFormRadio as FormRadio,
  LariFormSelect as FormSelect,
  LariFormTextarea as FormTextarea,
  LariFormField as FormField,
} from '../../../../dist/design-system/components/LariForm.js';

/**
 * LariForm wraps antd primitives instead of styled native elements. These
 * tests check the preserved native-event contract (onChange receiving
 * something with `.target.value`/`.target.checked`) rather than the old
 * `form-control-*` CSS classes, which no longer apply under antd.
 */
describe('LariForm', () => {
  it('uses the shared full-width control class for text, textarea, and single-select fields', () => {
    const { container } = render(
      <>
        <FormInput aria-label="name" />
        <FormTextarea aria-label="description" />
        <FormSelect aria-label="provider"><option>OpenAI</option></FormSelect>
      </>,
    );

    expect(screen.getByRole('textbox', { name: 'name' })).toHaveClass('lari-form-control--full-width');
    expect(screen.getByRole('textbox', { name: 'description' })).toHaveClass('lari-form-control--full-width');
    expect(container.querySelector('.ant-select.lari-form-control--full-width')).not.toBeNull();
  });

  it('FormInput/FormTextarea forward native change events', () => {
    const onInputChange = vi.fn();
    const onTextareaChange = vi.fn();
    render(
      <>
        <FormInput aria-label="name" onChange={onInputChange} />
        <FormTextarea aria-label="description" onChange={onTextareaChange} />
      </>,
    );

    fireEvent.change(screen.getByRole('textbox', { name: 'name' }), { target: { value: 'Acme' } });
    expect(onInputChange.mock.calls[0][0].target.value).toBe('Acme');

    fireEvent.change(screen.getByRole('textbox', { name: 'description' }), { target: { value: 'A note' } });
    expect(onTextareaChange.mock.calls[0][0].target.value).toBe('A note');
  });

  it('FormCheckbox/FormRadio expose target.checked on change', () => {
    const onCheckboxChange = vi.fn();
    const onRadioChange = vi.fn();
    render(
      <>
        <FormCheckbox aria-label="enabled" onChange={onCheckboxChange} />
        <FormRadio aria-label="choice" name="choice" onChange={onRadioChange} />
      </>,
    );

    fireEvent.click(screen.getByRole('checkbox', { name: 'enabled' }));
    expect(onCheckboxChange).toHaveBeenCalledWith({ target: { checked: true } });

    fireEvent.click(screen.getByRole('radio', { name: 'choice' }));
    expect(onRadioChange).toHaveBeenCalledWith({ target: { checked: true } });
  });

  it('FormSelect adapts <option> children into antd Select options and preserves onChange(event.target.value)', async () => {
    const onChange = vi.fn();
    render(
      <FormSelect aria-label="provider" value="" onChange={onChange}>
        <option value="">Choose a provider</option>
        <option>OpenAI</option>
        <option>Anthropic</option>
      </FormSelect>,
    );

    const select = screen.getByRole('combobox', { name: 'provider' });
    fireEvent.mouseDown(select);
    fireEvent.click(await screen.findByText('Anthropic'));

    expect(onChange).toHaveBeenCalledWith({ target: { value: 'Anthropic' } });
  });

  it('treats an empty option as a non-selectable placeholder', async () => {
    render(
      <FormSelect aria-label="provider" value="" onChange={vi.fn()}>
        <option value="">Choose a provider</option>
        <option>OpenAI</option>
      </FormSelect>,
    );

    fireEvent.mouseDown(screen.getByRole('combobox', { name: 'provider' }));

    expect(screen.queryByRole('option', { name: 'Choose a provider' })).not.toBeInTheDocument();
    expect(screen.getByRole('option', { name: 'OpenAI' })).toBeInTheDocument();
  });

  it('exposes required selection state to assistive technology', () => {
    render(
      <FormSelect aria-label="provider" required value="">
        <option value="">Choose a provider</option>
        <option>OpenAI</option>
      </FormSelect>,
    );

    expect(screen.getByRole('combobox', { name: 'provider' })).toHaveAttribute('aria-required', 'true');
  });

  it('associates a single control with its visible field label automatically', () => {
    render(<FormField label="Company name"><FormInput /></FormField>);

    const input = screen.getByRole('textbox', { name: 'Company name' });
    expect(input).toHaveAttribute('id');
    expect(screen.getByText('Company name').closest('label')).toHaveAttribute('for', input.getAttribute('id'));
  });
});

describe('LariForm labels and field wiring', () => {
  it('clicking the label of a checkbox or radio toggles it without a wrapping label', () => {
    const onCheckbox = vi.fn();
    const onRadio = vi.fn();
    render(
      <>
        <FormCheckbox onChange={onCheckbox}>Enable memory</FormCheckbox>
        <FormRadio name="mode" label="Strict" onChange={onRadio} />
      </>,
    );

    fireEvent.click(screen.getByText('Enable memory'));
    expect(onCheckbox).toHaveBeenCalledWith({ target: { checked: true } });
    fireEvent.click(screen.getByText('Strict'));
    expect(onRadio).toHaveBeenCalledWith({ target: { checked: true } });
    expect(screen.getByRole('checkbox', { name: 'Enable memory' })).toBeInTheDocument();
    expect(document.querySelectorAll('label label')).toHaveLength(0);
  });

  it('wires hint and error to the control and marks it invalid', () => {
    render(
      <FormField label="Budget" hint="Monthly limit" error="Must be positive" required>
        <FormInput />
      </FormField>,
    );

    const input = screen.getByRole('textbox', { name: 'Budget' });
    const describedBy = (input.getAttribute('aria-describedby') ?? '').split(' ');
    expect(describedBy).toHaveLength(2);
    const texts = describedBy.map((id) => document.getElementById(id)?.textContent);
    expect(texts).toEqual(['Must be positive', 'Monthly limit']);
    expect(input).toHaveAttribute('aria-invalid', 'true');
    expect(input).toHaveAttribute('aria-required', 'true');
  });

  it('shows only the hint, valid, when there is no error', () => {
    render(<FormField label="Name" hint="Visible in lists"><FormInput /></FormField>);

    const input = screen.getByRole('textbox', { name: 'Name' });
    expect(document.getElementById(input.getAttribute('aria-describedby') ?? '')?.textContent).toBe('Visible in lists');
    expect(input).not.toHaveAttribute('aria-invalid');
    expect(input).not.toHaveAttribute('aria-required');
  });

  it('puts the required mark on the label', () => {
    const { container } = render(<FormField label="Name" required><FormInput /></FormField>);

    expect(container.querySelector('.ant-form-item-required')).not.toBeNull();
    expect(screen.getByRole('textbox', { name: 'Name' })).toBeInTheDocument();
  });

  it('keeps an existing aria-describedby on the control', () => {
    render(<FormField label="Name" hint="Hint"><FormInput aria-describedby="other" /></FormField>);

    expect(screen.getByRole('textbox', { name: 'Name' }).getAttribute('aria-describedby')).toMatch(/^other lari-field-.*-hint$/);
  });
});

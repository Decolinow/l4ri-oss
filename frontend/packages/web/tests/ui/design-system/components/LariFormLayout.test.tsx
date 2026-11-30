import { describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen } from '@testing-library/react';
import {
  LariFormField,
  LariFormFooter,
  LariFormGrid,
  LariFormInput,
  LariFormNumber,
  LariFormSection,
  LariFormSelect,
  LariFormToggleField,
  describeMissingFields,
} from '../../../../dist/design-system/components/LariForm.js';
import { LariMultiSelect } from '../../../../dist/design-system/components/LariMultiSelect.js';

describe('LariFormGrid', () => {
  it('uses reusable column and field-span classes', () => {
    const { container } = render(
      <LariFormGrid columns={4}>
        <LariFormField label="A"><LariFormInput /></LariFormField>
        <LariFormField label="B" span={2}><LariFormInput /></LariFormField>
      </LariFormGrid>,
    );

    const grid = container.querySelector('.lari-form-grid') as HTMLElement;
    expect(grid).toHaveClass('lari-form-grid--columns-4');
    expect(grid).not.toHaveAttribute('style');
    expect(container.querySelector('.lari-form-field--span-2')).not.toBeNull();
    expect(container.querySelector('.lari-form-field--span-2')).not.toHaveAttribute('style');
  });

  it('defaults to the reusable two-column layout class', () => {
    const { container } = render(<LariFormGrid><span /></LariFormGrid>);
    expect(container.firstChild).toHaveClass('lari-form-grid--columns-2');
    expect(container.firstChild).not.toHaveAttribute('style');
  });
});

describe('LariFormSection', () => {
  it('names the region by its title and shows the description', () => {
    render(<LariFormSection title="Model" description="Sampling settings"><LariFormInput aria-label="x" /></LariFormSection>);

    expect(screen.getByRole('region', { name: 'Model' })).toBeInTheDocument();
    expect(screen.getByText('Sampling settings')).toBeInTheDocument();
  });
});

describe('describeMissingFields', () => {
  it('names the empty fields in order and returns nothing when all are filled', () => {
    expect(describeMissingFields([false, 'Name', null, 'Description', undefined])).toBe('Required: Name, Description');
    expect(describeMissingFields([false, undefined])).toBeUndefined();
  });
});

describe('LariFormFooter', () => {
  it('shows why the primary action is blocked only while a reason is set', () => {
    const { rerender } = render(
      <LariFormFooter blockedReason="Required: Name"><button type="button" disabled>Save</button></LariFormFooter>,
    );
    expect(screen.getByText('Required: Name')).toBeInTheDocument();

    rerender(<LariFormFooter blockedReason={undefined}><button type="button">Save</button></LariFormFooter>);
    expect(screen.queryByText('Required: Name')).toBeNull();
  });

  it('orders danger, Cancel, then the primary action', () => {
    const onCancel = vi.fn();
    render(
      <LariFormFooter onCancel={onCancel} danger={<button type="button">Delete</button>}>
        <button type="button">Save</button>
      </LariFormFooter>,
    );

    const labels = screen.getAllByRole('button').map((button) => button.textContent);
    expect(labels).toEqual(['Delete', 'Cancel', 'Save']);
    fireEvent.click(screen.getByRole('button', { name: 'Cancel' }));
    expect(onCancel).toHaveBeenCalledTimes(1);
  });

  it('omits Cancel without a handler and supports a sticky modifier and custom cancel label', () => {
    const { container, rerender } = render(<LariFormFooter><button type="button">Save</button></LariFormFooter>);
    expect(screen.queryByRole('button', { name: 'Cancel' })).toBeNull();
    expect(container.querySelector('.lari-form-footer--sticky')).toBeNull();

    rerender(<LariFormFooter sticky onCancel={() => undefined} cancelLabel="Close"><button type="button">Save</button></LariFormFooter>);
    expect(container.querySelector('.lari-form-footer--sticky')).not.toBeNull();
    expect(screen.getByRole('button', { name: 'Close' })).toBeInTheDocument();
  });
});

describe('LariFormFooter start slot', () => {
  it('renders start controls on the left before Cancel and the primary action', () => {
    render(
      <LariFormFooter onCancel={() => undefined} start={<span>Agent active</span>}>
        <button type="button">Save</button>
      </LariFormFooter>,
    );

    const order = Array.from(document.querySelectorAll('.lari-form-footer span, .lari-form-footer button'))
      .map((node) => node.textContent)
      .filter((text, index, all) => ['Agent active', 'Cancel', 'Save'].includes(text ?? '') && all.indexOf(text) === index);
    expect(order).toEqual(['Agent active', 'Cancel', 'Save']);
  });
});

describe('LariFormGrid auto columns', () => {
  it('uses the intrinsic auto-fill class so a dialog gets 2 or 3 columns and a phone 1', () => {
    const { container } = render(<LariFormGrid columns="auto"><span /></LariFormGrid>);
    expect(container.firstChild).toHaveClass('lari-form-grid', 'lari-form-grid--columns-auto');
    expect(container.firstChild).not.toHaveAttribute('style');
  });
});

describe('shared control height', () => {
  it('gives Input, Select, InputNumber and the multi-select the same control and width classes', () => {
    render(
      <LariFormGrid columns="auto">
        <LariFormField label="Name"><LariFormInput /></LariFormField>
        <LariFormField label="Kind">
          <LariFormSelect aria-label="Kind"><option value="a">A</option></LariFormSelect>
        </LariFormField>
        <LariFormField label="Timeout"><LariFormNumber min={1} max={120} defaultValue={30} /></LariFormField>
        <LariFormField label="Roles">
          <LariMultiSelect aria-label="Roles" options={[]} value={[]} onChange={() => undefined} allowCustomValues />
        </LariFormField>
      </LariFormGrid>,
    );

    const roots = [
      screen.getByRole('textbox', { name: 'Name' }),
      screen.getByRole('combobox', { name: 'Kind' }).closest('.ant-select') as HTMLElement,
      screen.getByRole('spinbutton', { name: 'Timeout' }).closest('.ant-input-number') as HTMLElement,
      screen.getByRole('combobox', { name: 'Roles' }).closest('.ant-select') as HTMLElement,
    ];
    for (const root of roots) {
      expect(root).toHaveClass('lari-form-control', 'lari-form-control--full-width');
      expect(root).not.toHaveAttribute('style');
    }
    expect(roots[3]).toHaveClass('lari-multi-select');
  });
});

describe('LariFormToggleField', () => {
  it('lays a checkbox out as a field: label row, control box, hint, described by the hint', () => {
    const onChange = vi.fn();
    const { container } = render(
      <LariFormGrid columns="auto">
        <LariFormField label="Risk"><LariFormInput /></LariFormField>
        <LariFormToggleField label="Approval" optionLabel="Require approval" hint="Pauses every call." checked={false} onChange={onChange} />
      </LariFormGrid>,
    );

    const field = container.querySelector('.lari-form-field--toggle') as HTMLElement;
    expect(field).toHaveClass('lari-form-field');
    expect(field.querySelector('.ant-form-item-label')).toHaveTextContent('Approval');
    const group = screen.getByRole('group', { name: 'Approval' });
    expect(group).toHaveClass('lari-form-toggle');
    const checkbox = screen.getByRole('checkbox', { name: 'Require approval' });
    expect(group).toContainElement(checkbox);
    expect(checkbox).toHaveAccessibleDescription('Pauses every call.');
    expect(field).not.toHaveAttribute('style');

    fireEvent.click(checkbox);
    expect(onChange).toHaveBeenCalledWith(true);
  });

  it('renders a switch whose own text toggles it', () => {
    const onChange = vi.fn();
    render(<LariFormToggleField label="Status" optionLabel="Active" control="switch" checked onChange={onChange} />);

    const toggle = screen.getByRole('switch', { name: 'Active' });
    expect(toggle).toBeChecked();
    fireEvent.click(screen.getByText('Active'));
    expect(onChange).toHaveBeenCalledWith(false);
  });

  it('can span columns and be disabled', () => {
    const { container } = render(
      <LariFormToggleField label="Status" optionLabel="Active" checked disabled span={2} onChange={() => undefined} />,
    );
    expect(container.querySelector('.lari-form-field--span-2')).not.toBeNull();
    expect(screen.getByRole('checkbox', { name: 'Active' })).toBeDisabled();
  });
});

describe('LariFormSection card variant', () => {
  it('adds the shared panel class only for the card variant', () => {
    const { container, rerender } = render(<LariFormSection title="Policy"><span /></LariFormSection>);
    expect(container.querySelector('.lari-form-section--card')).toBeNull();
    rerender(<LariFormSection title="Policy" variant="card"><span /></LariFormSection>);
    expect(container.querySelector('section')).toHaveClass('lari-form-section', 'lari-form-section--card');
  });
});

describe('LariFormFooter structure', () => {
  it('puts the start slot, the blocked reason and the actions in separate groups, in that order', () => {
    const { container } = render(
      <LariFormFooter onCancel={() => undefined} start={<span>Active</span>} blockedReason="Required: Name">
        <button type="button">Save</button>
      </LariFormFooter>,
    );
    const footer = container.querySelector('.lari-form-footer') as HTMLElement;
    const kinds = Array.from(footer.children).map((child) => {
      if (child.classList.contains('lari-form-footer__start')) return 'start';
      if (child.classList.contains('lari-form-footer__reason')) return 'reason';
      if (child.classList.contains('lari-form-footer__actions')) return 'actions';
      return 'other';
    });
    expect(kinds).toEqual(['start', 'reason', 'actions']);
    const actions = footer.querySelector('.lari-form-footer__actions') as HTMLElement;
    expect(actions).toContainElement(screen.getByRole('button', { name: 'Cancel' }));
    expect(actions).toContainElement(screen.getByRole('button', { name: 'Save' }));
    expect(actions).not.toHaveTextContent('Required: Name');
  });

  it('renders only the actions group when nothing else is set', () => {
    const { container } = render(<LariFormFooter><button type="button">Save</button></LariFormFooter>);
    const footer = container.querySelector('.lari-form-footer') as HTMLElement;
    expect(footer.children).toHaveLength(1);
    expect(footer.firstElementChild).toHaveClass('lari-form-footer__actions');
  });
});

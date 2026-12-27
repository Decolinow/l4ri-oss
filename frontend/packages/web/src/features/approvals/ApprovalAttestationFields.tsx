import { Checkbox, Radio } from 'antd';
import { t } from '../../i18n';
import type { ApprovalRequirement, ApprovalValues } from '../../types/chat';

/** True when every required statement is made: a required checkbox ticked, a required choice picked. */
export function approvalComplete(requirement: ApprovalRequirement | undefined | null, values: ApprovalValues): boolean {
  return (requirement?.fields ?? []).every((field) => {
    if (!field.required || field.type === 'Items') return true;
    const value = values[field.name];
    return field.type === 'Boolean' ? value === 'true' : !!value;
  });
}

/** True when the approval is a review of the call's items. */
export function reviewsItems(requirement: ApprovalRequirement | undefined | null): boolean {
  return (requirement?.fields ?? []).some((field) => field.type === 'Items');
}

/** The arguments a review does not already list as items, without record ids; the arguments as they are without a review. */
export function unreviewedArguments(
  requirement: ApprovalRequirement | undefined | null,
  args: Record<string, unknown> | null | undefined,
): Record<string, unknown> | null {
  if (!args || !reviewsItems(requirement)) return args ?? null;
  const listed = new Set(requirement!.fields.filter((field) => field.type === 'Items').map((field) => field.name));
  const rest = Object.entries(args).filter(([key]) => !listed.has(key) && !key.endsWith('Id'));
  return rest.length > 0 ? Object.fromEntries(rest) : null;
}

/** The items of an argument: a list as it is, one value as a single item, nothing when absent. */
function itemsOf(value: unknown): unknown[] {
  if (value === undefined || value === null || value === '') return [];
  return Array.isArray(value) ? value : [value];
}

const ISO_DATE_TIME = /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}/;

/** One item as a person reads it: its values, without the record ids. */
function itemText(item: unknown): string {
  if (typeof item !== 'object' || item === null) {
    const text = String(item);
    return ISO_DATE_TIME.test(text) && !Number.isNaN(Date.parse(text)) ? new Date(text).toLocaleString() : text;
  }
  return Object.entries(item)
    .filter(([key, value]) => !key.endsWith('Id') && value !== null && value !== '')
    .map(([, value]) => itemText(value))
    .join(' · ');
}

/** The statements a tool asks for before it may be approved. */
export const ApprovalAttestationFields = ({ requirement, values, onChange, disabled, arguments: args }: {
  requirement: ApprovalRequirement;
  values: ApprovalValues;
  onChange: (values: ApprovalValues) => void;
  disabled?: boolean;
  /** The arguments of the call, read by the `Items` fields. */
  arguments?: Record<string, unknown> | null;
}) => {
  const toggle = (name: string, index: number, keep: boolean) => {
    const dropped = new Set((values[name] ?? '').split(',').filter(Boolean).map(Number));
    if (keep) dropped.delete(index);
    else dropped.add(index);
    const next = { ...values };
    if (dropped.size > 0) next[name] = [...dropped].sort((a, b) => a - b).join(',');
    else delete next[name];
    onChange(next);
  };
  return (
  <fieldset className="approval-attestation" disabled={disabled}>
    <legend>{t(requirement.title)}</legend>
    {requirement.notice && <p className="approval-attestation__notice">{t(requirement.notice)}</p>}
    {requirement.fields.map((field) => {
      if (field.type === 'Items') {
        const items = itemsOf(args?.[field.name]);
        if (items.length === 0) return null;
        const dropped = new Set((values[field.name] ?? '').split(','));
        return <div className="approval-attestation__choice" role="group" aria-label={t(field.label)} key={field.name}>
          <span>{t(field.label)}</span>
          {items.map((item, index) => <Checkbox
            key={index}
            checked={!dropped.has(String(index))}
            disabled={disabled}
            onChange={(event) => toggle(field.name, index, event.target.checked)}
          >{itemText(item)}</Checkbox>)}
        </div>;
      }
      return field.type === 'Boolean'
      ? <Checkbox
        key={field.name}
        checked={values[field.name] === 'true'}
        disabled={disabled}
        onChange={(event) => onChange({ ...values, [field.name]: event.target.checked ? 'true' : 'false' })}
      >{t(field.label)}</Checkbox>
      : <div className="approval-attestation__choice" key={field.name}>
        <span>{t(field.label)}</span>
        <Radio.Group
          aria-label={t(field.label)}
          value={values[field.name]}
          disabled={disabled}
          options={(field.options ?? []).map((option) => ({ value: option.value, label: t(option.label) }))}
          onChange={(event) => onChange({ ...values, [field.name]: String(event.target.value) })}
        />
      </div>;
    })}
  </fieldset>
  );
};

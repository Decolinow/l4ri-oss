import React, { useState } from 'react';
import { Button, Flex, Input, Select } from 'antd';
import { LariModal } from '../../design-system/components/LariModal';
import { LariFormField as FormField } from '../../design-system/components/LariForm';
import { t } from '../../i18n';
import { LariUsdInput } from '../../design-system/components/LariUsdInput';
import { LariNumberInput } from '../../design-system/components/LariNumberInput';

export interface DialogField {
  name: string;
  label: string;
  kind?: 'text' | 'area' | 'number' | 'select' | 'multiple';
  required?: boolean;
  initial?: unknown;
  options?: { value: string; label: string }[];
  hint?: string;
  /** A number kept in US dollars, typed in reais when there is a rate. */
  inDollars?: boolean;
  /** Common answers, each filling the field with one click. */
  suggestions?: string[];
}

export interface PlanDialog {
  title: string;
  subtitle?: React.ReactNode;
  confirmLabel: string;
  danger?: boolean;
  fields: DialogField[];
  /** Returns whether the change was accepted; a refused one keeps the dialog open with what was typed. */
  submit: (values: Record<string, unknown>) => Promise<boolean>;
}

/** One dialog for every change of a plan: what will happen, the fields it needs and one button that does it. */
export function PlanActionDialog({ dialog, error, onClose }: { dialog: PlanDialog; error?: string | null; onClose: () => void }) {
  const [values, setValues] = useState<Record<string, unknown>>(() =>
    Object.fromEntries(dialog.fields.map((field) => [field.name, field.initial ?? (field.kind === 'multiple' ? [] : '')])));
  const [sending, setSending] = useState(false);
  const missing = dialog.fields.some((field) => field.required && String(values[field.name] ?? '').trim() === '');
  const set = (name: string, value: unknown) => setValues((current) => ({ ...current, [name]: value }));

  const confirm = async () => {
    setSending(true);
    const accepted = await dialog.submit(values);
    setSending(false);
    if (accepted) onClose();
  };

  return (
    <LariModal
      title={dialog.title}
      subtitle={dialog.subtitle}
      error={error}
      onClose={onClose}
      footer={(
        <Flex justify="flex-end" gap={8} wrap>
          <Button onClick={onClose}>{t('Close')}</Button>
          <Button type="primary" danger={dialog.danger} disabled={missing} loading={sending} onClick={() => void confirm()}>
            {dialog.confirmLabel}
          </Button>
        </Flex>
      )}
    >
      <Flex vertical gap="middle">
        {dialog.fields.map((field) => (
          <FormField key={field.name} label={field.label} hint={field.hint} required={field.required}>
            {field.kind === 'area' ? (
              <Input.TextArea aria-label={field.label} autoSize={{ minRows: 3, maxRows: 12 }} value={String(values[field.name])} onChange={(e) => set(field.name, e.target.value)} />
            ) : field.kind === 'number' && field.inDollars ? (
              <LariUsdInput aria-label={field.label} min={0} value={values[field.name] as number} onChange={(value) => set(field.name, value ?? '')} />
            ) : field.kind === 'number' ? (
              <LariNumberInput aria-label={field.label} min={0} value={values[field.name] as number} onChange={(value) => set(field.name, value ?? '')} />
            ) : field.kind === 'select' || field.kind === 'multiple' ? (
              <Select aria-label={field.label} mode={field.kind === 'multiple' ? 'multiple' : undefined} options={field.options} value={(values[field.name] || undefined) as string} onChange={(value) => set(field.name, value)} />
            ) : (
              <Input aria-label={field.label} value={String(values[field.name])} onChange={(e) => set(field.name, e.target.value)} />
            )}
            {field.suggestions && (
              <Flex gap="small" wrap className="lari-u-margin-top-8px">
                {field.suggestions.map((suggestion) => <Button key={suggestion} size="small" onClick={() => set(field.name, suggestion)}>{suggestion}</Button>)}
              </Flex>
            )}
          </FormField>
        ))}
      </Flex>
    </LariModal>
  );
}

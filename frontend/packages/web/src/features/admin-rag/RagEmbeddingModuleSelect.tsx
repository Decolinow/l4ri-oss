import React from 'react';
import { t } from '../../i18n';
import { Input, Select } from 'antd';
import type { ChatClientOption } from '../admin/ChatClientSelect';

/**
 * The embedding module of a collection: the registered model-provider modules as a plain select (no search box, so it does not read
 * as a search field). Empty means the host default. Without a known list it degrades to free text, so the form never blocks. The
 * popup opens with a small gap under the control and is wide enough for a module name, so it does not sit on the label below.
 */
export function RagEmbeddingModuleSelect({
  value,
  onChange,
  options,
  placeholder,
  'aria-label': ariaLabel,
}: {
  value: string | null | undefined;
  onChange: (value: string | null) => void;
  options: ChatClientOption[] | undefined;
  placeholder: string;
  'aria-label': string;
}) {
  if (!options || options.length === 0) {
    return (
      <Input
        aria-label={ariaLabel}
        value={value || ''}
        onChange={(event) => onChange(event.target.value || null)}
        placeholder={placeholder}
      />
    );
  }
  const known = options.some((option) => option.value === value);
  return (
    <Select
      aria-label={ariaLabel}
      allowClear
      virtual={false}
      className="lari-form-control lari-form-control--full-width"
      classNames={{ popup: { root: 'rag-embedding-select-popup' } }}
      popupMatchSelectWidth={false}
      placement="bottomLeft"
      placeholder={t('Server default')}
      value={value || undefined}
      options={value && !known ? [{ value, label: t('{name} (not enabled)', { name: value }) }, ...options] : options}
      onChange={(next) => onChange(next ?? null)}
    />
  );
}

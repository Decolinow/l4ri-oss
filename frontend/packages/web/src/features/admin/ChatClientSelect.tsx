import { Input, Select } from 'antd';
import type { ModuleStatus } from '../../types';
import { t } from '../../i18n';

export interface ChatClientOption {
  value: string;
  label: string;
}

/** The model-provider modules enabled for the tenant, as chat client choices. Undefined when the list is not known. */
export function chatClientOptions(modules: ModuleStatus[] | undefined): ChatClientOption[] | undefined {
  if (!modules) return undefined;
  return modules
    .filter((module) => module.category === 'ModelProvider' && module.isEnabled)
    .map((module) => ({ value: module.name, label: module.displayName }));
}

/**
 * Chooses the registered chat client (model provider module) that runs a supporting model call such as reranking.
 * Empty means the host default. Without a known list the field degrades to free text, so the form never blocks.
 */
export function ChatClientSelect({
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
      showSearch
      virtual={false}
      className="lari-u-width-100-percent"
      placeholder={t('Server default')}
      value={value || undefined}
      options={value && !known ? [{ value, label: t('{name} (not enabled)', { name: value }) }, ...options] : options}
      onChange={(next) => onChange(next ?? null)}
    />
  );
}

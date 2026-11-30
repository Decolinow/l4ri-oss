import React, { useMemo, useState } from 'react';
import { Flex, Input, InputNumber, Select, Switch, Typography } from 'antd';
import { LariComboSelect } from '../../design-system/components/LariComboSelect';
import type { ModuleModelOption, ModuleParameterDefinition, ModuleParameterType } from '../../types';

const CUSTOM_MODEL = '__custom-model__';
const URL_PROTOCOLS = ['http:', 'https:', 'ws:', 'wss:'];

/** Where the model list of a catalog-backed parameter stands. */
export type ModelOptionsState =
  | { status: 'loading' }
  | { status: 'unavailable' }
  | { status: 'ready'; models: ModuleModelOption[] };

/** The type a parameter is rendered with: the declared one, or free text for an API that declares none. */
export function effectiveParameterType(parameter: ModuleParameterDefinition): ModuleParameterType | undefined {
  if (parameter.isSecret) return 'secret';
  return parameter.type;
}

/** Splits a comma-separated list value into its entries. */
export function parseListValue(value: string): string[] {
  return value.split(',').map((entry) => entry.trim()).filter(Boolean);
}

function matchesPattern(parameter: ModuleParameterDefinition, text: string): boolean {
  if (!parameter.validationPattern) return true;
  try {
    return new RegExp(parameter.validationPattern).test(text);
  } catch {
    // A pattern this engine cannot read is left to the server.
    return true;
  }
}

function patternMessage(parameter: ModuleParameterDefinition): string {
  const allowed = parameter.allowedValues?.length ? ` or one of: ${parameter.allowedValues.map((option) => option.value).join(', ')}` : '';
  return `${parameter.displayName} must use the format ${parameter.formatHint ?? parameter.validationPattern}${allowed}.`;
}

function isAllowedUrl(value: string): boolean {
  try {
    const parsed = new URL(value);
    return URL_PROTOCOLS.includes(parsed.protocol) && parsed.hostname.length > 0;
  } catch {
    return false;
  }
}

/**
 * Returns a message when the draft value does not fit the parameter's declared type, or null.
 * An empty value is always accepted: it clears the setting.
 */
export function validateModuleParameter(parameter: ModuleParameterDefinition, value: string): string | null {
  const text = value.trim();
  // An inferred type only picks the control; the server does not enforce it, so neither does the form.
  if (!text || parameter.isHostPinned || parameter.typeInferred) return null;
  switch (effectiveParameterType(parameter)) {
    case 'bool':
      return text.toLowerCase() === 'true' || text.toLowerCase() === 'false' ? null : `${parameter.displayName} must be on or off.`;
    case 'int':
    case 'decimal': {
      const number = Number(text);
      if (!Number.isFinite(number) || (parameter.type === 'int' && !Number.isInteger(number))) {
        return `${parameter.displayName} must be ${parameter.type === 'int' ? 'a whole number' : 'a number'}.`;
      }
      if (parameter.min != null && number < parameter.min) return `${parameter.displayName} must be at least ${parameter.min}.`;
      if (parameter.max != null && number > parameter.max) return `${parameter.displayName} must be at most ${parameter.max}.`;
      return null;
    }
    case 'enum':
      if (!parameter.allowedValues?.length) return null;
      if (parameter.allowedValues.some((option) => option.value.toLowerCase() === text.toLowerCase())) return null;
      if (parameter.allowCustomValue) return matchesPattern(parameter, text) ? null : patternMessage(parameter);
      return `${parameter.displayName} must be one of: ${parameter.allowedValues.map((option) => option.value).join(', ')}.`;
    case 'string':
      return matchesPattern(parameter, text) ? null : patternMessage(parameter);
    case 'url':
      return isAllowedUrl(text) ? null : `${parameter.displayName} must be an absolute http or https URL.`;
    default:
      return null;
  }
}

function legacyInputType(parameter: ModuleParameterDefinition): 'password' | 'url' | 'number' | 'text' {
  if (parameter.isSecret) return 'password';
  if (/(url|endpoint)$/i.test(parameter.name)) return 'url';
  if (/(seconds|attempts|port|count|tokens|dimension)/i.test(parameter.name)) return 'number';
  return 'text';
}

function modelLabel(model: ModuleModelOption): string {
  const deprecated = model.lifecycle && /deprecat|retir/i.test(model.lifecycle) ? ' (deprecated)' : '';
  return model.name && model.name !== model.id ? `${model.name} (${model.id})${deprecated}` : `${model.id}${deprecated}`;
}

function ModelCatalogField({
  parameter,
  inputId,
  value,
  onChange,
  disabled,
  autoFocus,
  options,
}: FieldProps & { options: ModelOptionsState | undefined }) {
  const models = options?.status === 'ready' ? options.models : [];
  const comboOptions = useMemo(
    () => [
      ...models.map((model) => ({ value: model.id, label: modelLabel(model), title: model.description ?? undefined })),
      // The static choices of the descriptor (a curated list) when the provider has no live catalog.
      ...(parameter.allowedValues ?? []).filter((option) => !models.some((model) => model.id === option.value)).map((option) => ({ value: option.value, label: option.label })),
    ],
    [models, parameter.allowedValues],
  );
  return (
    <LariComboSelect
      id={inputId}
      aria-label={parameter.displayName}
      value={value}
      onChange={onChange}
      options={comboOptions}
      allowCustom={parameter.allowCustomValue !== false}
      customLabel="Custom model id…"
      customPlaceholder="Enter the model id"
      customAriaLabel={`${parameter.displayName} (custom model id)`}
      emptyHint="The model list is not available yet. Enable the module and save its credentials, then reopen this dialog to choose from the provider's models, or type a model id."
      loading={!options || options.status === 'loading'}
      allowClear={!parameter.isRequired}
      required={parameter.isRequired && !parameter.isHostPinned}
      placeholder={parameter.defaultValue ?? 'Select a model'}
      disabled={disabled}
      autoFocus={autoFocus}
    />
  );
}

interface FieldProps {
  parameter: ModuleParameterDefinition;
  inputId: string;
  value: string;
  onChange: (value: string) => void;
  disabled?: boolean;
  autoFocus?: boolean;
}

/**
 * One module parameter rendered with the control its declared type calls for: a switch for a flag, a numeric input
 * with its range and unit, a select for fixed choices, a tag list for a list, a model select for a catalog-backed
 * parameter, a masked input for a secret, a validated input for a URL. A parameter without a declared type keeps the
 * plain text input.
 */
export function ModuleParameterField({
  parameter,
  inputId,
  value,
  onChange,
  disabled,
  autoFocus,
  modelOptions,
}: FieldProps & { modelOptions?: ModelOptionsState }) {
  const type = effectiveParameterType(parameter);
  if (parameter.isHostPinned) {
    // A value the host owns is shown, not offered for editing: no field, no placeholder, and a secret never shows its value.
    const hasValue = value.trim() !== '';
    const text = parameter.isSecret
      ? (hasValue ? 'Set (hidden)' : 'Not set')
      : (hasValue ? `${value}${parameter.unit ? ` ${parameter.unit}` : ''}` : 'Not set');
    return <output id={inputId} className="lari-readonly-value">{text}</output>;
  }
  const isLocked = disabled;
  const effective = value !== '' ? value : (parameter.defaultValue ?? '');
  const error = validateModuleParameter(parameter, value);
  const common = { parameter, inputId, value, onChange, disabled: isLocked, autoFocus };

  let control: React.ReactNode;
  if (parameter.optionsSource === 'model-catalog') {
    control = <ModelCatalogField {...common} options={modelOptions} />;
  } else if (type === 'bool') {
    control = (
      <Switch
        id={inputId}
        aria-label={parameter.displayName}
        checked={effective.trim().toLowerCase() === 'true'}
        disabled={isLocked}
        onChange={(checked) => onChange(checked ? 'true' : 'false')}
      />
    );
  } else if (type === 'int' || type === 'decimal') {
    control = (
      <InputNumber
        id={inputId}
        aria-label={parameter.displayName}
        className="lari-u-width-100-percent"
        value={value.trim() === '' || !Number.isFinite(Number(value)) ? null : Number(value)}
        min={parameter.min ?? undefined}
        max={parameter.max ?? undefined}
        step={type === 'int' ? 1 : 0.1}
        precision={type === 'int' ? 0 : undefined}
        placeholder={parameter.defaultValue ?? undefined}
        suffix={parameter.unit ?? undefined}
        disabled={isLocked}
        autoFocus={autoFocus}
        onChange={(next) => onChange(next === null || next === undefined ? '' : String(next))}
      />
    );
  } else if (type === 'enum') {
    control = (
      <LariComboSelect
        id={inputId}
        aria-label={parameter.displayName}
        value={value}
        onChange={onChange}
        options={(parameter.allowedValues ?? []).map((option) => ({ value: option.value, label: option.label }))}
        allowCustom={Boolean(parameter.allowCustomValue)}
        customPlaceholder={parameter.formatHint ?? 'Enter a value'}
        status={error ? 'error' : undefined}
        allowClear={!parameter.isRequired}
        placeholder={parameter.defaultValue ?? 'Select a value'}
        disabled={isLocked}
        autoFocus={autoFocus}
      />
    );
  } else if (type === 'list') {
    control = (
      <Select
        id={inputId}
        aria-label={parameter.displayName}
        mode="tags"
        className="lari-u-width-100-percent"
        tokenSeparators={[',']}
        placeholder={parameter.defaultValue ?? 'Type a value and press Enter'}
        disabled={isLocked}
        value={parseListValue(value)}
        open={false}
        onChange={(next) => onChange(next.join(','))}
      />
    );
  } else {
    // Secret, url and plain text. A parameter that declares no type keeps the name-based hint of the older API.
    const inputType = type === 'secret' ? 'password'
      : type === 'url' ? 'url'
        : type === 'string' ? 'text'
          : legacyInputType(parameter);
    control = (
      <Input
        id={inputId}
        type={inputType}
        required={parameter.isRequired && !parameter.isHostPinned}
        autoComplete={parameter.isSecret ? 'new-password' : undefined}
        placeholder={parameter.defaultValue ?? parameter.formatHint ?? (parameter.isSecret ? 'Enter secret value' : 'Enter value')}
        value={value}
        status={error ? 'error' : undefined}
        onChange={(event) => onChange(event.target.value)}
        disabled={isLocked}
        autoFocus={autoFocus}
      />
    );
  }

  // The wrapper keeps a switch at its natural width inside the stretching column of the dialog.
  return (
    <>
      <div>{control}</div>
      {error && <Typography.Text type="danger" role="alert">{error}</Typography.Text>}
    </>
  );
}

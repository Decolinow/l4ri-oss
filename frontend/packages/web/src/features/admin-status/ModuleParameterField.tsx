import React, { useMemo, useState } from 'react';
import { Button, Flex, Input, Select, Switch, Typography } from 'antd';
import { LariComboSelect } from '../../design-system/components/LariComboSelect';
import type { ModuleModelOption, ModuleParameterDefinition, ModuleParameterType } from '../../types';
import { t } from '../../i18n';
import { LariNumberInput } from '../../design-system/components/LariNumberInput';

const CUSTOM_MODEL = '__custom-model__';
const URL_PROTOCOLS = ['http:', 'https:', 'ws:', 'wss:'];

/** What the server answers for a secret that has a value; the value itself is never sent. */
const SAVED_SECRET = '****';
/** The draft of a saved secret the person chose to remove. */
const REMOVE_SECRET = '\u0000remove';

/**
 * The value to send for a parameter, or null when there is nothing to save. A saved secret whose replacement was left empty
 * is kept: only "Remove" clears it.
 */
export function moduleParameterChange(parameter: ModuleParameterDefinition, draft: string): string | null {
  if (parameter.isHostPinned || draft === (parameter.value ?? '')) return null;
  if (parameter.isSecret && parameter.value === SAVED_SECRET) {
    if (draft === REMOVE_SECRET) return '';
    if (draft === '') return null;
  }
  return draft;
}

/** Where the model list of a catalog-backed parameter stands. */
export type ModelOptionsState =
  | { status: 'loading' }
  | { status: 'unavailable' }
  | { status: 'ready'; models: ModuleModelOption[] };

/** The model lists of a dialog by the kind they were asked for; the default list of the module has no entry here. */
export type ModelOptionsByKind = Record<string, ModelOptionsState>;

/** Reads the model list a parameter shows: the list of its kind when it names one, else the default list of the module. */
export function modelOptionsFor(
  parameter: ModuleParameterDefinition,
  defaults: ModelOptionsState | undefined,
  byKind: ModelOptionsByKind | undefined,
): ModelOptionsState | undefined {
  return parameter.modelKind ? byKind?.[parameter.modelKind] : defaults;
}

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
  const values = { name: parameter.displayName, format: String(parameter.formatHint ?? parameter.validationPattern) };
  return parameter.allowedValues?.length
    ? t('{name} must use the format {format} or one of: {options}.', { ...values, options: parameter.allowedValues.map((option) => option.value).join(', ') })
    : t('{name} must use the format {format}.', values);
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
      return text.toLowerCase() === 'true' || text.toLowerCase() === 'false' ? null : t('{name} must be on or off.', { name: parameter.displayName });
    case 'int':
    case 'decimal': {
      const number = Number(text);
      if (!Number.isFinite(number) || (parameter.type === 'int' && !Number.isInteger(number))) {
        return parameter.type === 'int'
          ? t('{name} must be a whole number.', { name: parameter.displayName })
          : t('{name} must be a number.', { name: parameter.displayName });
      }
      if (parameter.min != null && number < parameter.min) return t('{name} must be at least {min}.', { name: parameter.displayName, min: parameter.min });
      if (parameter.max != null && number > parameter.max) return t('{name} must be at most {max}.', { name: parameter.displayName, max: parameter.max });
      return null;
    }
    case 'enum':
      if (!parameter.allowedValues?.length) return null;
      if (parameter.allowedValues.some((option) => option.value.toLowerCase() === text.toLowerCase())) return null;
      if (parameter.allowCustomValue) return matchesPattern(parameter, text) ? null : patternMessage(parameter);
      return t('{name} must be one of: {options}.', { name: parameter.displayName, options: parameter.allowedValues.map((option) => option.value).join(', ') });
    case 'string':
      return matchesPattern(parameter, text) ? null : patternMessage(parameter);
    case 'url':
      return isAllowedUrl(text) ? null : t('{name} must be an absolute http or https URL.', { name: parameter.displayName });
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
  const deprecated = model.lifecycle && /deprecat|retir/i.test(model.lifecycle) ? ` ${t('(deprecated)')}` : '';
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
      customLabel={t('Custom model id…')}
      customPlaceholder={t('Enter the model id')}
      customAriaLabel={t('{name} (custom model id)', { name: parameter.displayName })}
      emptyHint={t("The model list is not available yet. Enable the module and save its credentials, then reopen this dialog to choose from the provider's models, or type a model id.")}
      loading={!options || options.status === 'loading'}
      allowClear={!parameter.isRequired}
      required={parameter.isRequired && !parameter.isHostPinned}
      placeholder={parameter.defaultValue ?? t('Select a model')}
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
  modelOptionsByKind,
}: FieldProps & { modelOptions?: ModelOptionsState; modelOptionsByKind?: ModelOptionsByKind }) {
  const type = effectiveParameterType(parameter);
  if (parameter.isHostPinned) {
    // A value the host owns is shown, not offered for editing: no field, no placeholder, and a secret never shows its value.
    const hasValue = value.trim() !== '';
    const text = parameter.isSecret
      ? (hasValue ? t('Set (hidden)') : t('Not set'))
      : (hasValue ? `${value}${parameter.unit ? ` ${parameter.unit}` : ''}` : t('Not set'));
    return <output id={inputId} className="lari-readonly-value">{text}</output>;
  }
  const isLocked = disabled;
  const effective = value !== '' ? value : (parameter.defaultValue ?? '');
  const error = validateModuleParameter(parameter, value);
  const common = { parameter, inputId, value, onChange, disabled: isLocked, autoFocus };

  const hasSavedSecret = parameter.isSecret && parameter.value === SAVED_SECRET;
  // A saved secret is never put in a field: typing there would add to the mask and save that as the key.
  if (hasSavedSecret && (value === SAVED_SECRET || value === REMOVE_SECRET)) {
    const removing = value === REMOVE_SECRET;
    return (
      <Flex gap={8} align="center" wrap>
        <output id={inputId} className="lari-readonly-value">{removing ? t('Removed when you save') : t('Saved (hidden)')}</output>
        {removing ? (
          <Button size="small" disabled={disabled} onClick={() => onChange(SAVED_SECRET)}>{t('Keep it')}</Button>
        ) : (
          <>
            <Button size="small" disabled={disabled} aria-label={t('Replace {name}', { name: parameter.displayName })} onClick={() => onChange('')}>{t('Replace')}</Button>
            {!parameter.isRequired && (
              <Button size="small" type="text" danger disabled={disabled} aria-label={t('Remove {name}', { name: parameter.displayName })} onClick={() => onChange(REMOVE_SECRET)}>{t('Remove')}</Button>
            )}
          </>
        )}
      </Flex>
    );
  }

  let control: React.ReactNode;
  if (parameter.optionsSource === 'model-catalog') {
    control = <ModelCatalogField {...common} options={modelOptionsFor(parameter, modelOptions, modelOptionsByKind)} />;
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
      <LariNumberInput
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
        customPlaceholder={parameter.formatHint ?? t('Enter a value')}
        status={error ? 'error' : undefined}
        allowClear={!parameter.isRequired}
        placeholder={parameter.defaultValue ?? t('Select a value')}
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
        placeholder={parameter.defaultValue ?? t('Type a value and press Enter')}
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
        placeholder={parameter.defaultValue ?? parameter.formatHint ?? (parameter.isSecret ? t('Enter secret value') : t('Enter value'))}
        value={value}
        status={error ? 'error' : undefined}
        onChange={(event) => onChange(event.target.value)}
        disabled={isLocked}
        autoFocus={autoFocus || hasSavedSecret}
      />
    );
  }

  // The wrapper keeps a switch at its natural width inside the stretching column of the dialog.
  return (
    <>
      <div>{control}</div>
      {hasSavedSecret && (
        <Flex gap={8} align="center" wrap>
          <Typography.Text type="secondary">{t('Leave empty to keep the saved value.')}</Typography.Text>
          <Button size="small" type="link" disabled={disabled} onClick={() => onChange(SAVED_SECRET)}>{t('Cancel')}</Button>
        </Flex>
      )}
      {error && <Typography.Text type="danger" role="alert">{error}</Typography.Text>}
    </>
  );
}

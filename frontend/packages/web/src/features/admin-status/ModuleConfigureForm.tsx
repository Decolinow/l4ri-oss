import React, { useState } from 'react';
import { Typography } from 'antd';
import { LariClampedText } from '../../design-system/components/LariClampedText';
import { LariFormGrid, LariFormSection } from '../../design-system/components/LariForm';
import { LariStatusTag } from '../../design-system/components/LariStatusTag';
import { LariTechnicalDetails } from '../../design-system/components/LariTechnicalDetails';
import type { ModuleParameterDefinition, ModuleStatus } from '../../types';
import { humanize } from '../../utils/labels';
import { ModelOptionsState, ModuleParameterField, validateModuleParameter } from './ModuleParameterField';

/** Parameters shown without opening anything when none is required, so the dialog never opens as a bare "Advanced" line. */
const MINIMUM_VISIBLE_PARAMETERS = 3;

/** Words for the module setting names an operator meets most; any other name is split into words by `humanize`. */
const PARAMETER_LABELS: Readonly<Record<string, string>> = {
  ApiKey: 'API key',
  BaseUrl: 'Base URL',
  Endpoint: 'Endpoint',
  ConnectionString: 'Connection string',
  Model: 'Model',
  SecretAccessKey: 'Secret access key',
  AccessKeyId: 'Access key ID',
};

/** A module setting named in words ("API key"), never as the raw field name (`ApiKey`). */
export function moduleParameterLabel(name: string): string {
  return PARAMETER_LABELS[name] ?? humanize(name);
}

/** "API key missing", "API key and Base URL missing", "3 settings missing": the amber line of the module list. */
export function describeMissingParameters(names: readonly string[]): string {
  const labels = names.map(moduleParameterLabel);
  if (labels.length === 0) return '';
  if (labels.length === 1) return `${labels[0]} missing`;
  if (labels.length === 2) return `${labels[0]} and ${labels[1]} missing`;
  return `${labels.length} settings missing`;
}

/**
 * Splits the parameters of a module into the ones a person needs to see (required, secret, owned by the host, or a model choice)
 * and the advanced rest, which sits in a closed disclosure. When nothing is primary the first few stay visible.
 */
export function splitModuleParameters(parameters: readonly ModuleParameterDefinition[]): {
  primary: ModuleParameterDefinition[];
  advanced: ModuleParameterDefinition[];
} {
  const isPrimary = (parameter: ModuleParameterDefinition) =>
    parameter.isRequired || parameter.isSecret || parameter.isHostPinned || parameter.optionsSource === 'model-catalog';
  let primary = parameters.filter(isPrimary);
  if (primary.length === 0) primary = parameters.slice(0, MINIMUM_VISIBLE_PARAMETERS);
  return { primary, advanced: parameters.filter((parameter) => !primary.includes(parameter)) };
}

/** A control that needs the full row: a list, an address and a model catalog read badly in half a dialog. */
function needsFullRow(parameter: ModuleParameterDefinition): boolean {
  return parameter.type === 'list' || parameter.type === 'url' || parameter.optionsSource === 'model-catalog';
}

/** The one tag a field carries: who owns it, else whether it is required, else whether it is a secret. */
function fieldTag(parameter: ModuleParameterDefinition) {
  if (parameter.isHostPinned) return <LariStatusTag status="Host-managed" labels={{ "Host-managed": "Host-managed" }} tone="neutral" />;
  if (parameter.isRequired) return <LariStatusTag status="Required" tone="warning" />;
  if (parameter.isSecret) return <LariStatusTag status="Secret" tone="neutral" />;
  return null;
}

/**
 * The body of the Configure dialog of a module: one explanation, then the settings in two columns, the optional ones under
 * "Advanced settings (N)". A value the host owns is a read-only value (see `ModuleParameterField`), its sentence is said once here.
 */
export function ModuleConfigureForm({
  module,
  parameters,
  values,
  onValueChange,
  disabled,
  modelOptions,
}: {
  module: ModuleStatus | null;
  parameters: ModuleParameterDefinition[];
  values: Record<string, string>;
  onValueChange: (name: string, value: string) => void;
  disabled?: boolean;
  modelOptions?: ModelOptionsState;
}) {
  const [advancedOpen, setAdvancedOpen] = useState(false);
  const allLocked = parameters.length > 0 && parameters.every((parameter) => parameter.isHostPinned);
  const anyLocked = parameters.some((parameter) => parameter.isHostPinned);
  const { primary, advanced } = splitModuleParameters(parameters);
  const advancedInvalid = advanced.some((parameter) => validateModuleParameter(parameter, values[parameter.name] ?? '') !== null);

  const renderParameter = (parameter: ModuleParameterDefinition) => {
    const inputId = `module-${module?.name ?? 'configuration'}-${parameter.name}`;
    const tag = fieldTag(parameter);
    return (
      <div key={parameter.name} className={['lari-module-param', needsFullRow(parameter) ? 'lari-module-param--wide' : ''].filter(Boolean).join(' ')}>
        <div className="lari-module-param__head">
          <label htmlFor={inputId} className="lari-module-param__label">{parameter.displayName}</label>
          {tag}
        </div>
        <ModuleParameterField
          parameter={parameter}
          inputId={inputId}
          value={values[parameter.name] ?? ''}
          onChange={(next) => onValueChange(parameter.name, next)}
          disabled={disabled}
          autoFocus={parameter === parameters[0]}
          modelOptions={modelOptions}
        />
        {parameter.description && (
          <Typography.Text type="secondary" className="lari-module-param__hint">
            <LariClampedText text={parameter.description} lines={1} maxWidth={420} />
          </Typography.Text>
        )}
      </div>
    );
  };

  return (
    <div className="lari-module-configure">
      <Typography.Paragraph type="secondary">
        {allLocked
          ? 'These settings are managed by the host operator in server configuration and cannot be changed here.'
          : 'Set tenant-specific parameter values. Secret values are encrypted and never shown again.'}
        {!allLocked && anyLocked ? ' Settings marked Host-managed are set in server configuration and cannot be changed here.' : ''}
      </Typography.Paragraph>

      <LariFormSection title={allLocked ? 'Host-managed settings' : 'Settings'}>
        <LariFormGrid columns={2} className="lari-module-grid">{primary.map(renderParameter)}</LariFormGrid>
      </LariFormSection>

      {advanced.length > 0 && (
        <details
          className="lari-advanced-settings"
          open={advancedOpen || advancedInvalid}
          onToggle={(event) => setAdvancedOpen(event.currentTarget.open)}
        >
          <summary>{`Advanced settings (${advanced.length})`}</summary>
          <LariFormGrid columns={2} className="lari-module-grid">{advanced.map(renderParameter)}</LariFormGrid>
        </details>
      )}

      {module?.hostConfigurationKey && (
        <LariTechnicalDetails>
          Host configuration key: <code>{module.hostConfigurationKey}</code>
        </LariTechnicalDetails>
      )}
    </div>
  );
}

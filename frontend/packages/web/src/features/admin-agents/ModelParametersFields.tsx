import { AgentProviderModel } from '../../types';
import { LariFormField, LariFormGrid } from '../../design-system/components/LariForm';
import { t } from '../../i18n';
import { LariNumberInput } from '../../design-system/components/LariNumberInput';

const supportsParameter = (
  model: AgentProviderModel | undefined,
  parameter: string
) => !model
  || model.supportedParameters.length === 0
  || model.supportedParameters.includes(parameter);

interface ModelParameters {
  temperature: number | null;
  topP: number | null;
  topK: number | null;
  maxOutputTokens: number | null;
}

/**
 * Temperature/topP/topK/maxTokens as one four-column row, each disabled per-field based on what
 * the selected model reports as supported. Collapses to one column on narrow screens.
 */
export function ModelParametersFields({
  values,
  selectedModel,
  onChange,
  problems = {},
}: {
  values: ModelParameters;
  selectedModel: AgentProviderModel | undefined;
  onChange: (patch: Partial<ModelParameters>) => void;
  /** Why a field cannot be saved. The fields do not clamp: a value stays as typed. */
  problems?: Partial<Record<keyof ModelParameters, string>>;
}) {
  return (
    <LariFormGrid columns={4}>
      <LariFormField label={t('Temperature')} hint={t('0 to 2')} error={problems.temperature}>
        <LariNumberInput
          className="lari-u-width-100-percent"
          step={0.1}
          value={values.temperature}
          disabled={!supportsParameter(selectedModel, 'temperature')}
          onChange={(value) => onChange({ temperature: value })}
          placeholder={t('Model default')}
        />
      </LariFormField>
      <LariFormField label={t('Top P')} hint={t('0.01 to 1')} error={problems.topP}>
        <LariNumberInput
          className="lari-u-width-100-percent"
          step={0.05}
          value={values.topP}
          disabled={!supportsParameter(selectedModel, 'top_p')}
          onChange={(value) => onChange({ topP: value })}
          placeholder={t('Model default')}
        />
      </LariFormField>
      <LariFormField label={t('Top K')} error={problems.topK}>
        <LariNumberInput
          className="lari-u-width-100-percent"
          step={1}
          value={values.topK}
          disabled={!supportsParameter(selectedModel, 'top_k')}
          onChange={(value) => onChange({ topK: value })}
          placeholder={t('Model default')}
        />
      </LariFormField>
      <LariFormField label={t('Max tokens')} error={problems.maxOutputTokens}>
        <LariNumberInput
          className="lari-u-width-100-percent"
          step={1}
          value={values.maxOutputTokens}
          disabled={!supportsParameter(selectedModel, 'max_tokens')}
          onChange={(value) => onChange({ maxOutputTokens: value })}
          placeholder={t('Model default')}
        />
      </LariFormField>
    </LariFormGrid>
  );
}

export { supportsParameter };

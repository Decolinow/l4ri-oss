import { AgentProviderModel } from '../../types';
import { InputNumber } from 'antd';
import { LariFormField, LariFormGrid } from '../../design-system/components/LariForm';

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
}: {
  values: ModelParameters;
  selectedModel: AgentProviderModel | undefined;
  onChange: (patch: Partial<ModelParameters>) => void;
}) {
  return (
    <LariFormGrid columns={4}>
      <LariFormField label="Temperature" hint="0 to 2">
        <InputNumber
          className="lari-u-width-100-percent"
          min={0}
          max={2}
          step={0.1}
          value={values.temperature}
          disabled={!supportsParameter(selectedModel, 'temperature')}
          onChange={(value) => onChange({ temperature: value })}
          placeholder="Model default"
        />
      </LariFormField>
      <LariFormField label="Top P" hint="0.01 to 1">
        <InputNumber
          className="lari-u-width-100-percent"
          min={0.01}
          max={1}
          step={0.05}
          value={values.topP}
          disabled={!supportsParameter(selectedModel, 'top_p')}
          onChange={(value) => onChange({ topP: value })}
          placeholder="Model default"
        />
      </LariFormField>
      <LariFormField label="Top K">
        <InputNumber
          className="lari-u-width-100-percent"
          min={1}
          step={1}
          value={values.topK}
          disabled={!supportsParameter(selectedModel, 'top_k')}
          onChange={(value) => onChange({ topK: value })}
          placeholder="Model default"
        />
      </LariFormField>
      <LariFormField label="Max tokens">
        <InputNumber
          className="lari-u-width-100-percent"
          min={1}
          step={1}
          value={values.maxOutputTokens}
          disabled={!supportsParameter(selectedModel, 'max_tokens')}
          onChange={(value) => onChange({ maxOutputTokens: value })}
          placeholder="Model default"
        />
      </LariFormField>
    </LariFormGrid>
  );
}

export { supportsParameter };

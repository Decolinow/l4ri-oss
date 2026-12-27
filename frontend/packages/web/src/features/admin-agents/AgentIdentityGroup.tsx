import { agentDisplayName } from '../../utils/agentName';
import React from 'react';
import {
  LariFormField as FormField,
  LariFormGrid as FormGrid,
  LariFormSection as FormSection,
} from '../../design-system/components/LariForm';
import {
  LariFormInput as FormInput,
  LariFormTextarea as FormTextarea,
  LariFormSelect as FormSelect,
  LariMultiSelect as MultiSelect,
  LariSettingToggle as SettingToggle,
  LariComboSelect,
} from '../../design-system/components';
import { AdminAgent, AgentExecutionKind, AgentExecutionProfile, AgentProvider, ModuleStatus } from '../../types';
import { catalogDescription } from '../admin/catalogList';
import { KnowledgeScopeField } from '../admin-rag/KnowledgeScopeField';
import { supportsParameter } from './ModelParametersFields';
import { agentFieldProblems } from './agentLimits';
import { type AgentDraft } from './agentDraft';
import { TemplateAgentField } from './NewAgentSteps';
import { EXECUTION_KIND_LABELS } from './agentLabels';
import { LockOutlined } from '@ant-design/icons';
import { AgentEditorGroup } from './AgentEditorDialog';
import { FromHostTag } from './AgentEditorSummary';
import { t, tn, getLanguage } from '../../i18n';
import { normalizeProviderName } from './agentToolGroups';
import type { ReactNode } from 'react';
import type { Dispatch, SetStateAction } from 'react';

/** The model in the list, with its list price per million tokens when the price catalog knows it. */
function modelOptionLabel(model: { id: string; name: string; inputPricePerMillion?: number | null; outputPricePerMillion?: number | null }, usdToBrl: number | null) {
  const name = model.name && model.name !== model.id ? `${model.name} (${model.id})` : model.id;
  if (model.inputPricePerMillion == null || model.outputPricePerMillion == null) return name;
  const reais = (usd: number) => new Intl.NumberFormat(getLanguage(), { minimumFractionDigits: 2, maximumFractionDigits: 2 }).format(usd * usdToBrl!);
  return usdToBrl
    ? `${name} · ${t('R$ {input} in / {output} out per million tokens', { input: reais(model.inputPricePerMillion), output: reais(model.outputPricePerMillion) })}`
    : `${name} · ${t('US$ {input} in / {output} out per million tokens', { input: model.inputPricePerMillion, output: model.outputPricePerMillion })}`;
}

const executionKindLabels = EXECUTION_KIND_LABELS;

/** Name, execution type, model, description, tags, channels and reply language. */
export function AgentIdentityGroup({
  agentDraft,
  setAgentDraft,
  agents,
  modules,
  agentProviders,
  executionProfiles,
  hidden,
  isNewAgent,
  isHostEditing,
  isCliAgent,
  automaticProviderAllowed,
  profilesForKind,
  selectedProfile,
  selectedConnection,
  selectedAgentProvider,
  templateId,
  chooseTemplate,
  touched,
  touch,
  fieldProblems,
  setProviderOptionsNotice,
  usdToBrl,
  hostHint,
}: {
  agentDraft: AgentDraft;
  setAgentDraft: Dispatch<SetStateAction<AgentDraft>>;
  agents: AdminAgent[];
  modules: ModuleStatus[];
  agentProviders: AgentProvider[];
  executionProfiles: AgentExecutionProfile[];
  hidden: boolean;
  isNewAgent: boolean;
  isHostEditing: boolean;
  isCliAgent: boolean;
  automaticProviderAllowed: boolean;
  profilesForKind: AgentExecutionProfile[];
  selectedProfile: AgentExecutionProfile | undefined;
  selectedConnection: AgentExecutionProfile['connections'][number] | undefined;
  selectedAgentProvider: AgentProvider | undefined;
  templateId: string;
  chooseTemplate: (agentId: string) => Promise<void>;
  touched: Record<string, boolean>;
  touch: (field: string) => void;
  fieldProblems: ReturnType<typeof agentFieldProblems>;
  setProviderOptionsNotice: Dispatch<SetStateAction<string | null>>;
  usdToBrl: number | null;
  hostHint: (field: string) => ReactNode;
}) {
  const executionKindOptions: AgentExecutionKind[] = [
    'lari',
    ...Array.from(new Set(executionProfiles.map((profile) => profile.executionKind))),
  ];
  // Keep an existing agent's type visible even when this host no longer offers it.
  if (!executionKindOptions.includes(agentDraft.executionKind)) {
    executionKindOptions.push(agentDraft.executionKind);
  }
  const agentTagOptions = Array.from(
    new Set(
      [...agents.flatMap((agent) => agent.tags || []), ...agentDraft.tags]
        .map((tag) => tag.trim())
        .filter(Boolean)
    )
  )
    .sort((left, right) => left.localeCompare(right))
    .map((tag) => ({ value: tag, label: tag }));

  const selectAgentModel = (modelId: string) => {
    const model = selectedAgentProvider?.models.find((candidate) => candidate.id === modelId);
    setAgentDraft((current) => ({
      ...current,
      modelId,
      temperature: supportsParameter(model, 'temperature') ? current.temperature : null,
      topP: supportsParameter(model, 'top_p') ? current.topP : null,
      topK: supportsParameter(model, 'top_k') ? current.topK : null,
      maxOutputTokens: supportsParameter(model, 'max_tokens') ? current.maxOutputTokens : null,
    }));
  };

  const modelHint = (() => {
    if (selectedAgentProvider && selectedAgentProvider.models.length === 0) {
      return <>{t('The provider model catalog is unavailable. Enter a model id manually.')} {hostHint('modelId')}</>;
    }
    if (!selectedAgentProvider && !automaticProviderAllowed) {
      return <>{t('Choose a provider first: a model belongs to its provider.')} {hostHint('modelId')}</>;
    }
    return hostHint('modelId');
  })();
  const modelPlaceholder = selectedAgentProvider ? t('Select a model') : automaticProviderAllowed ? t('Automatic') : t('Model id');

  return (
    <AgentEditorGroup id="agent-editor-identity" hidden={hidden}>
      {isNewAgent && (
        <TemplateAgentField agents={agents} value={templateId} onChange={(id) => void chooseTemplate(id)} />
      )}
      <FormSection title={t('Identity and model')}>
        <FormGrid columns={2}>
          <FormField
            label={t('Name')}
            required
            className={isHostEditing ? 'agent-editor__field--host' : undefined}
            hint={isHostEditing ? <><FromHostTag /> {t('The name cannot be changed.')}</> : undefined}
            error={touched.name && !agentDraft.name.trim() ? t('Enter a name.') : fieldProblems.name}
          >
            <FormInput
              value={isHostEditing ? agentDisplayName(agentDraft.name) : agentDraft.name}
              disabled={isHostEditing}
              prefix={isHostEditing ? <LockOutlined aria-hidden="true" /> : undefined}
              onBlur={() => touch('name')}
              onChange={(event) =>
                setAgentDraft({
                  ...agentDraft,
                  name: event.target.value,
                })
              }
            />
          </FormField>
          {executionKindOptions.length > 1 && (
            <FormField label={t('Execution type')}>
              <FormSelect
                aria-label={t('Execution type')}
                value={agentDraft.executionKind}
                onChange={(event) =>
                  setAgentDraft({
                    ...agentDraft,
                    executionKind: event.target.value as AgentExecutionKind,
                    executionProfileId: null,
                    providerConnectionId: null,
                    modelId: '',
                    temperature: null,
                    topP: null,
                    topK: null,
                    maxOutputTokens: null,
                  })
                }
              >
                {executionKindOptions.map((kind) => (
                  <option key={kind} value={kind}>
                    {executionKindLabels[kind] ?? kind}
                  </option>
                ))}
              </FormSelect>
            </FormField>
          )}
          {isCliAgent ? (
            <>
              <FormField label={t('Profile')} required>
                <FormSelect
                  aria-label={t('Execution profile')}
                  value={agentDraft.executionProfileId ?? ''}
                  onChange={(event) =>
                    setAgentDraft({
                      ...agentDraft,
                      executionProfileId: event.target.value || null,
                      providerConnectionId: null,
                      modelId: '',
                    })
                  }
                >
                  <option value="">
                    {profilesForKind.length === 0
                      ? t('No profile available')
                      : t('Select a profile')}
                  </option>
                  {agentDraft.executionProfileId && !selectedProfile && (
                    <option value={agentDraft.executionProfileId}>
                      {t('{name} (unavailable)', { name: agentDraft.executionProfileId })}
                    </option>
                  )}
                  {profilesForKind.map((profile) => (
                    <option key={profile.profileId} value={profile.profileId}>
                      {profile.profileId}
                    </option>
                  ))}
                </FormSelect>
              </FormField>
              <FormField label={t('Connection')} required>
                <FormSelect
                  aria-label={t('Provider connection')}
                  value={agentDraft.providerConnectionId ?? ''}
                  disabled={!selectedProfile}
                  onChange={(event) =>
                    setAgentDraft({
                      ...agentDraft,
                      providerConnectionId: event.target.value || null,
                      modelId: '',
                    })
                  }
                >
                  <option value="">{t('Select a connection')}</option>
                  {agentDraft.providerConnectionId && !selectedConnection && (
                    <option value={agentDraft.providerConnectionId}>
                      {t('{name} (unavailable)', { name: agentDraft.providerConnectionId })}
                    </option>
                  )}
                  {selectedProfile?.connections.map((connection) => (
                    <option key={connection.id} value={connection.id}>
                      {connection.id} ({connection.provider})
                    </option>
                  ))}
                </FormSelect>
              </FormField>
              <FormField
                label={t('Model')}
                required
                hint={selectedConnection
                  ? (selectedConnection.models.length === 0
                    ? t('The connection lists no models. Enter a model id manually.')
                    : undefined)
                  : t('Choose a connection to pick from its models, or type a model id.')}
              >
                <LariComboSelect
                  aria-label={t('Model')}
                  value={agentDraft.modelId}
                  options={(selectedConnection?.models ?? []).map((model) => ({
                    value: model.id,
                    label: model.name && model.name !== model.id ? `${model.name} (${model.id})` : model.id,
                  }))}
                  customLabel={t('Custom model id…')}
                  customPlaceholder={t('Enter the model id')}
                  placeholder={selectedConnection ? t('Select a model') : t('Model id')}
                  onChange={(modelId) => setAgentDraft({ ...agentDraft, modelId })}
                />
              </FormField>
            </>
          ) : (
            <>
              <FormField
                label={t('Provider')}
                required={!automaticProviderAllowed}
                hint={hostHint('chatClientName')}
                error={touched.provider && !automaticProviderAllowed && !agentDraft.chatClientName.trim() ? t('Choose a provider.') : undefined}
              >
                <FormSelect
                  aria-label={t('Provider')}
                  onBlur={() => touch('provider')}
                  allowClear={false}
                  value={selectedAgentProvider?.name ?? agentDraft.chatClientName}
                  onChange={(event) => {
                    const provider = agentProviders.find(
                      (candidate) =>
                        normalizeProviderName(candidate.name) ===
                        normalizeProviderName(event.target.value)
                    );
                    // Provider settings belong to the provider they were set for.
                    const clearedCount = Object.keys(agentDraft.providerOptions).length;
                    setProviderOptionsNotice(clearedCount > 0
                      ? tn(clearedCount, 'Cleared {count} provider setting of the previous provider.', 'Cleared {count} provider settings of the previous provider.')
                      : null);
                    setAgentDraft({
                      ...agentDraft,
                      chatClientName: provider?.name || event.target.value,
                      modelId: (provider?.defaultModelId
                        && provider.models.some((model) => model.id === provider.defaultModelId)
                        ? provider.defaultModelId
                        : provider?.models[0]?.id) || '',
                      temperature: null,
                      topP: null,
                      topK: null,
                      maxOutputTokens: null,
                      providerOptions: {},
                    });
                  }}
                >
                  <option value="">
                    {automaticProviderAllowed
                      ? t('Automatic (first configured provider)')
                      : agentProviders.length === 0 ? t('No provider configured') : t('Select a model provider')}
                  </option>
                  {agentProviders.map((provider) => (
                    <option key={provider.name} value={provider.name}>
                      {modules.find((module) => normalizeProviderName(module.name) === normalizeProviderName(provider.name))?.displayName || provider.name}
                    </option>
                  ))}
                </FormSelect>
              </FormField>
              <FormField label={t('Model')} required={!automaticProviderAllowed} hint={modelHint}>
                <LariComboSelect
                  aria-label={t('Model')}
                  value={agentDraft.modelId}
                  options={(selectedAgentProvider?.models ?? []).map((model) => ({
                    value: model.id,
                    label: modelOptionLabel(model, usdToBrl),
                  }))}
                  customLabel={t('Custom model id…')}
                  customPlaceholder={t('Enter the model id')}
                  placeholder={modelPlaceholder}
                  onChange={selectAgentModel}
                  disabled={!automaticProviderAllowed && !agentDraft.chatClientName.trim()}
                />
              </FormField>
            </>
          )}
          <FormField
            label={t('Description')}
            required
            span={2}
            hint={t(agentDraft.description) !== agentDraft.description
              ? <>{hostHint('description')} {t('Shown to people as: {text}', { text: catalogDescription(agentDraft.description) })}</>
              : hostHint('description')}
            error={touched.description && !agentDraft.description.trim() ? t('Describe what the agent is for.') : fieldProblems.description}
          >
            <FormTextarea
              value={agentDraft.description}
              onBlur={() => touch('description')}
              autoSize={{ minRows: 2, maxRows: 6 }}
              onChange={(event) =>
                setAgentDraft({
                  ...agentDraft,
                  description: event.target.value,
                })
              }
            />
          </FormField>
          <KnowledgeScopeField
            value={agentDraft.tags.find((tag) => tag.startsWith('scope:'))?.slice('scope:'.length) ?? ''}
            onChange={(scope) =>
              setAgentDraft({
                ...agentDraft,
                tags: [...agentDraft.tags.filter((tag) => !tag.startsWith('scope:')), ...(scope ? [`scope:${scope}`] : [])],
              })
            }
          />
          <FormField label={t('Tags')} span={2} hint={hostHint('tags')}>
            <MultiSelect
              aria-label={t('Agent tags')}
              placeholder={t('Select or add tags')}
              searchPlaceholder={t('Search or add a tag')}
              allowCustomValues
              options={agentTagOptions}
              value={agentDraft.tags}
              onChange={(tags) =>
                setAgentDraft({
                  ...agentDraft,
                  tags,
                })
              }
            />
          </FormField>
        </FormGrid>
        <div className="agent-editor__setting">
          <SettingToggle
            title={t('Agent active')}
            description={t('Turn this off to stop using the agent without deleting it.')}
            checked={agentDraft.isEnabled}
            onChange={(isEnabled) => setAgentDraft({ ...agentDraft, isEnabled })}
          />
        </div>
        {([
          ['web', t('Web')],
          ['whatsapp', 'WhatsApp'],
          ['alexa', 'Alexa'],
          ['api', 'API'],
        ] as const).map(([channel, label]) => (
          <div className="agent-editor__setting" key={channel}>
            <SettingToggle
              title={t('Serves {channel}', { channel: label })}
              description={agentDraft.disabledChannels.includes(channel)
                ? t('The agent refuses requests from this channel.')
                : t('The agent answers requests from this channel.')}
              checked={!agentDraft.disabledChannels.includes(channel)}
              onChange={(serves) => setAgentDraft({
                ...agentDraft,
                disabledChannels: serves
                  ? agentDraft.disabledChannels.filter((disabled) => disabled !== channel)
                  : [...agentDraft.disabledChannels, channel],
              })}
            />
          </div>
        ))}
        <FormGrid columns={1}>
          <FormField label={t('Reply language')} hint={t('A language the person picked in their preferences comes first.')}>
            <FormSelect
              aria-label={t('Reply language')}
              value={agentDraft.replyLanguage}
              onChange={(event) => setAgentDraft({ ...agentDraft, replyLanguage: event.target.value })}
            >
              <option value="pt-BR">{t('Portuguese (Brazil)')}</option>
              <option value="en-US">{t('English')}</option>
            </FormSelect>
          </FormField>
        </FormGrid>
      </FormSection>
    </AgentEditorGroup>
  );
}

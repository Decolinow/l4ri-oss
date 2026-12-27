import React from 'react';
import {
  LariFormField as FormField,
  LariFormGrid as FormGrid,
  LariFormSection as FormSection,
} from '../../design-system/components/LariForm';
import { LariFormSelect as FormSelect, LariMultiSelect as MultiSelect } from '../../design-system/components';
import { MemoryPolicy, RagCollection, RagPolicy } from '../../types';
import { searchChoiceName } from '../admin-rag/RagSearchPresets';
import { useAgentMemory } from './agentMemory';
import { AgentMemorySettings } from './AgentMemorySettings';
import { type AgentDraft } from './agentDraft';
import { AgentEditorGroup } from './AgentEditorDialog';
import { t } from '../../i18n';
import type { useAgentCatalogs } from './useAgentCatalogs';
import type { Dispatch, SetStateAction } from 'react';

/** The empty choice of the search rules names the organization's rule when one is marked. */
function organizationSearchDefault(policies: readonly RagPolicy[]): string {
  const rule = policies.find((policy) => policy.isTenantDefault);
  return rule ? t('Organization default: {name}', { name: t(searchChoiceName(rule.hybridSearch)) }) : t("Your organization's default");
}
/** Knowledge collections, search and memory rules. */
export function AgentKnowledgeGroup({
  agentDraft,
  setAgentDraft,
  ragCollections,
  references,
  ragPolicies,
  memoryPolicies,
  memory,
  hidden,
  isCliAgent,
}: {
  agentDraft: AgentDraft;
  setAgentDraft: Dispatch<SetStateAction<AgentDraft>>;
  ragCollections: RagCollection[];
  references: ReturnType<typeof useAgentCatalogs>['references'];
  ragPolicies: RagPolicy[];
  memoryPolicies: MemoryPolicy[];
  memory: ReturnType<typeof useAgentMemory>;
  hidden: boolean;
  isCliAgent: boolean;
}) {
  const collectionChoices: { vectorStoreName: string; name: string; isEnabled: boolean }[] = ragCollections.length > 0
    ? ragCollections
    : (references?.collections ?? []).map((collection) => ({ vectorStoreName: collection.id, name: collection.name, isEnabled: true }));

  return (
    <AgentEditorGroup id="agent-editor-knowledge" title={t('Knowledge and memory')} hidden={hidden}>
      <FormSection title={t('Knowledge collections')} description={t('The collections this agent may search.')}>
        {collectionChoices.length === 0 ? (
          <p className="agent-editor__empty">{t('No knowledge collections are available.')}</p>
        ) : (
          <MultiSelect
            aria-label={t('Knowledge collections')}
            placeholder={t('Select knowledge collections')}
            searchPlaceholder={t('Search knowledge collections')}
            options={collectionChoices.map((collection) => ({
              value: collection.vectorStoreName,
              label: collection.name,
              searchText: `${collection.name} ${collection.vectorStoreName}`,
              disabled: !collection.isEnabled,
            }))}
            value={agentDraft.knowledgeBases}
            onChange={(knowledgeBases) =>
              setAgentDraft((current) => {
                const known = new Set(
                  collectionChoices.map((collection) => collection.vectorStoreName)
                );
                return {
                  ...current,
                  knowledgeBases: [
                    ...current.knowledgeBases.filter((value) => !known.has(value)),
                    ...knowledgeBases,
                  ],
                };
              })
            }
          />
        )}
      </FormSection>

      <FormSection
        title={t('Knowledge search and memory rules')}
        description={t('Use different search and memory rules for this agent only. Leave both on the default unless you need that.')}
      >
        <FormGrid columns={2}>
          <FormField label={t('Knowledge search rules')}>
            <FormSelect
              aria-label={t('Knowledge search rules')}
              value={agentDraft.ragPolicyId || ''}
              onChange={(event) =>
                setAgentDraft({
                  ...agentDraft,
                  ragPolicyId: event.target.value || null,
                })
              }
            >
              <option value="">{organizationSearchDefault(ragPolicies)}</option>
              {ragPolicies.map((policy) => (
                <option key={policy.id} value={policy.id}>
                  {policy.name}
                </option>
              ))}
            </FormSelect>
          </FormField>
          <FormField label={t('Memory rules')}>
            <FormSelect
              aria-label={t('Memory rules')}
              value={agentDraft.memoryPolicyId || ''}
              onChange={(event) =>
                setAgentDraft({
                  ...agentDraft,
                  memoryPolicyId: event.target.value || null,
                })
              }
            >
              <option value="">{t("Your organization's default")}</option>
              {memoryPolicies.map((policy) => (
                <option key={policy.id} value={policy.id}>
                  {policy.name}
                </option>
              ))}
            </FormSelect>
          </FormField>
        </FormGrid>
      </FormSection>
      {memory.draft && !isCliAgent && (
        <AgentMemorySettings draft={memory.draft} onChange={memory.change} boundToRules={Boolean(agentDraft.memoryPolicyId)} />
      )}
    </AgentEditorGroup>
  );
}

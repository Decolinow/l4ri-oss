import { t } from '../../i18n';
import { chatClientOptions } from '../admin/ChatClientSelect';
import type { ModuleStatus } from '../../types';
import React, { useCallback, useEffect, useState } from 'react';
import {
  LariFormCheckbox as FormCheckbox,
  LariFormField as FormField,
  LariFormFooter as FormFooter,
  describeMissingFields,
  LariFormGrid as FormGrid,
  LariFormSection,
} from '../../design-system/components';
import { searchChoiceName, searchChoiceOf, searchChoices, searchPresets, type RagSearchChoice } from './RagSearchPresets';
import { useHydeAvailable } from './ragSearchSettings';
import { useApiRequest } from '../../hooks/useApiRequest';
import { AdminLoadFailure, useLoadFailure } from '../admin/loadFailure';
import { useAuth } from '../../app/AuthContext';
import { useLariConfirm } from '../../design-system/hooks';
import { LariDataTable as EntityTable, LariEmptyState as EmptyState, LariLoader, LariModal as Modal } from '../../design-system/components';
import {
  ChunkingOptions,
  HybridSearchConfig,
  RagPolicy,
  RagPolicyUsage,
  defaultChunkingOptions,
  defaultHybridSearchConfig,
} from '../../types';
import { HybridSearchConfigFields } from './HybridSearchConfigFields';
import { ChunkingOptionsFields } from './ChunkingOptionsFields';
import { Button, Collapse, Flex, Input, Radio, Tag, Typography } from 'antd';
import { LariStatusTag } from '../../design-system/components/LariStatusTag';
import { lariIcons } from '../../design-system/icons/lariIcons';
import { FileTextOutlined as FileText, LoadingOutlined as Loader2, SaveOutlined as Save } from '@ant-design/icons';
import { LariPageSkeleton } from '../../design-system/components/LariPageSkeleton';

interface PolicyDraft {
  name: string;
  description: string;
  queryLogEnabled: boolean;
  hybridSearch: HybridSearchConfig;
  choice: RagSearchChoice;
  isTenantDefault: boolean;
  chunkingEnabled: boolean;
  chunking: ChunkingOptions;
}

const emptyPolicy: PolicyDraft = {
  name: '',
  description: '',
  queryLogEnabled: true,
  hybridSearch: defaultHybridSearchConfig,
  choice: 'meaning',
  isTenantDefault: false,
  chunkingEnabled: false,
  chunking: defaultChunkingOptions,
};

const PolicyIcon = lariIcons.policy;

export default function RagPoliciesPanel({
  modules,
  onNotice,
  onError,
  readOnly = false,
}: {
  /** Lists only: no create, edit or delete. */
  readOnly?: boolean;
  /** Used to offer the enabled model providers where a chat client is chosen. */
  modules?: ModuleStatus[];
  onNotice: (message: string) => void;
  onError: (message: string | null) => void;
}) {
  const chatClients = chatClientOptions(modules);
  const requestJson = useApiRequest();
  const loadFailure = useLoadFailure();
  const { apiFetch } = useAuth();
  const { confirm } = useLariConfirm();
  const [policies, setPolicies] = useState<RagPolicy[]>([]);
  const [usage, setUsage] = useState<ReadonlyMap<string, string[]>>(new Map());
  const [showAdvanced, setShowAdvanced] = useState(false);
  const [editingPolicy, setEditingPolicy] = useState<RagPolicy | null>(null);
  const [draft, setDraft] = useState<PolicyDraft>(emptyPolicy);
  const [showEditor, setShowEditor] = useState(false);
  const [isLoading, setIsLoading] = useState(true);
  const [isSaving, setIsSaving] = useState(false);
  const hydeAvailable = useHydeAvailable(showEditor);

  const loadPolicies = useCallback(async () => {
    const data = await requestJson('/api/admin/rag/policies') as RagPolicy[];
    setPolicies(data);
    // Best effort: without it the column is empty.
    const used = await (requestJson('/api/admin/rag/policies/usage') as Promise<unknown>).catch(() => []);
    setUsage(new Map((Array.isArray(used) ? used as RagPolicyUsage[] : []).map((item) => [item.policyId, item.agents])));
  }, [requestJson]);

  useEffect(() => {
    setIsLoading(true);
    loadPolicies()
      .catch(loadFailure.fail)
      .finally(() => setIsLoading(false));
  }, [loadPolicies, onError, loadFailure.attempt]);

  const beginPolicy = (policy?: RagPolicy) => {
    setEditingPolicy(policy || null);
    setDraft(policy
      ? {
          name: policy.name,
          description: policy.description,
          queryLogEnabled: policy.queryLogEnabled,
          hybridSearch: policy.hybridSearch,
          choice: searchChoiceOf(policy.hybridSearch),
          isTenantDefault: policy.isTenantDefault === true,
          chunkingEnabled: Boolean(policy.chunking),
          chunking: policy.chunking || defaultChunkingOptions,
        }
      : emptyPolicy);
    setShowAdvanced(false);
    setShowEditor(true);
  };

  const savePolicy = async () => {
    setIsSaving(true);
    onError(null);
    try {
      const saved = await requestJson(
        editingPolicy
          ? `/api/admin/rag/policies/${editingPolicy.id}`
          : '/api/admin/rag/policies',
        {
          method: editingPolicy ? 'PUT' : 'POST',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify({
            name: draft.name,
            description: draft.description || null,
            hybridSearch: draft.hybridSearch,
            isTenantDefault: draft.isTenantDefault,
            chunking: draft.chunkingEnabled ? draft.chunking : null,
            // The server keeps the stored value when chunking is omitted, so
            // switching the override off has to ask for the clear explicitly.
            clearChunking: !draft.chunkingEnabled,
            queryLogEnabled: draft.queryLogEnabled,
          }),
        }
      ) as RagPolicy;
      await loadPolicies();
      setShowEditor(false);
      onNotice(t('Rule {name} saved.', { name: saved.name }));
    } catch (error) {
      onError(error instanceof Error ? error.message : t('Failed to save the rule.'));
    } finally {
      setIsSaving(false);
    }
  };

  const deletePolicy = async (policy: RagPolicy) => {
    if (!(await confirm(t('Delete the rule {name}?', { name: policy.name })))) return;
    setIsSaving(true);
    onError(null);
    try {
      const response = await apiFetch(`/api/admin/rag/policies/${policy.id}`, {
        method: 'DELETE',
      });
      if (!response.ok) throw new Error(t('Could not delete the rule.'));
      await loadPolicies();
      onNotice(t('Rule deleted.'));
    } catch (error) {
      onError(error instanceof Error ? error.message : t('Failed to delete the rule.'));
    } finally {
      setIsSaving(false);
    }
  };

  if (isLoading) {
    return <LariPageSkeleton label={t('Loading search rules')} rows={6} card />;
  }

  if (loadFailure.failure) {
    return <AdminLoadFailure error={loadFailure.failure.error} subject={t('Search rules')} onRetry={loadFailure.retry} />;
  }

  return (
    <>
      <div className="admin-stack">
        <EntityTable
          newLabel={readOnly ? undefined : t('New rule')}
          onNew={() => beginPolicy()}
          items={policies}
          getKey={(policy) => policy.id}
          onEdit={readOnly ? undefined : (policy) => beginPolicy(policy)}
          onDelete={readOnly ? undefined : (policy) => deletePolicy(policy)}
          getRowLabel={(policy) => policy.name}
          searchPlaceholder={t('Search the rules…')}
          getSearchText={(policy) => `${policy.name} ${policy.description}`}
          emptyState={
            <EmptyState
              description={readOnly ? t('No search rules yet.') : t('Create a search rule to reuse the same settings in several assistants.')}
              action={readOnly ? undefined : { label: t('Create rule'), onClick: () => beginPolicy() }}
            />
          }
          columns={[
            {
              header: t('Rule'),
              render: (policy) => (
                <div className="entity-table__title">
                  <span className="entity-card__icon"><PolicyIcon aria-hidden className="lari-u-font-size-16px" /></span>
                  <div>
                    <strong>{policy.name}</strong>
                    {policy.isTenantDefault && <Tag>{t('Organization default')}</Tag>}
                    <small>{policy.description || t('No description')}</small>
                  </div>
                </div>
              ),
            },
            {
              header: t('Search'),
              render: (policy) => t(searchChoiceName(policy.hybridSearch)),
            },
            {
              header: t('Used by'),
              render: (policy) => usage.get(policy.id)?.join(', ') || '—',
            },
            {
              header: t('Query log'),
              render: (policy) => (
                <LariStatusTag status={policy.queryLogEnabled ? 'Enabled' : 'Disabled'} />
              ),
            },
          ]}
        />
      </div>

      {showEditor && (
        <Modal
          title={editingPolicy ? t('Edit search rule') : t('New search rule')}
          subtitle={editingPolicy?.name || t('Search settings that assistants can share')}
          icon={<FileText aria-hidden className="lari-u-font-size-18px" />}
          onClose={() => setShowEditor(false)}
          wide
          footer={(
            <FormFooter
              onCancel={() => setShowEditor(false)}
              blockedReason={describeMissingFields([!draft.name.trim() && t('Name')])}
            >
              <Button
                type="primary"
                icon={isSaving ? <Loader2 aria-hidden  className="spin lari-u-font-size-15px" /> : <Save aria-hidden className="lari-u-font-size-15px" />}
                disabled={isSaving || !draft.name.trim()}
                onClick={savePolicy}
              >
                {t('Save rule')}
              </Button>
            </FormFooter>
          )}
        >
          <FormGrid columns={2}>
            <FormField label={t('Name')} required>
              <Input
                autoFocus
                value={draft.name}
                onChange={(event) => setDraft({ ...draft, name: event.target.value })}
              />
            </FormField>
            <FormField label={t('Description')}>
              <Input
                value={draft.description}
                onChange={(event) => setDraft({ ...draft, description: event.target.value })}
              />
            </FormField>
            <FormCheckbox
                checked={draft.queryLogEnabled}
                onChange={(event) => setDraft({
                  ...draft,
                  queryLogEnabled: event.target.checked,
                })}
            >{t('Record the query log')}</FormCheckbox>
            <FormCheckbox
                checked={draft.isTenantDefault}
                onChange={(event) => setDraft({ ...draft, isTenantDefault: event.target.checked })}
            >{t('Organization default')}</FormCheckbox>
          </FormGrid>

          <LariFormSection title={t('How to search')}>
            <Radio.Group
              aria-label={t('How to search')}
              value={draft.choice}
              onChange={(event) => {
                const choice = event.target.value as RagSearchChoice;
                setDraft({ ...draft, choice, hybridSearch: choice === 'custom' ? draft.hybridSearch : searchPresets[choice] });
                if (choice === 'custom') setShowAdvanced(true);
              }}
            >
              <Flex vertical gap="small">
                {searchChoices.map((choice) => (
                  <Flex key={choice.value} vertical>
                    <Radio value={choice.value}>{t(choice.label)}</Radio>
                    <Typography.Text type="secondary">{t(choice.help)}</Typography.Text>
                  </Flex>
                ))}
              </Flex>
            </Radio.Group>
            <Collapse
              ghost
              activeKey={showAdvanced ? ['advanced'] : []}
              onChange={(keys) => setShowAdvanced(keys.length > 0)}
              items={[{
                key: 'advanced',
                label: t('Advanced'),
                children: (
                  <HybridSearchConfigFields
                    chatClients={chatClients}
                    hydeAvailable={hydeAvailable}
                    value={draft.hybridSearch}
                    onChange={(patch) => {
                      const hybridSearch = { ...draft.hybridSearch, ...patch };
                      setDraft({ ...draft, hybridSearch, choice: searchChoiceOf(hybridSearch) });
                    }}
                  />
                ),
              }]}
            />
          </LariFormSection>

          <FormCheckbox
              checked={draft.chunkingEnabled}
              onChange={(event) => setDraft({
                ...draft,
                chunkingEnabled: event.target.checked,
              })}
          >{t('Override import chunking defaults')}</FormCheckbox>
          {draft.chunkingEnabled && (
            <LariFormSection title={t('Chunking')}>
              <ChunkingOptionsFields
                value={draft.chunking}
                onChange={(patch) => setDraft({
                  ...draft,
                  chunking: { ...draft.chunking, ...patch },
                })}
              />
            </LariFormSection>
          )}
        </Modal>
      )}
    </>
  );
}







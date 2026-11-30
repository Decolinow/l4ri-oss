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
import { useApiRequest } from '../../hooks/useApiRequest';
import { AdminLoadFailure, useLoadFailure } from '../admin/loadFailure';
import { useAuth } from '../../app/AuthContext';
import { useLariConfirm } from '../../design-system/hooks';
import { LariDataTable as EntityTable, LariEmptyState as EmptyState, LariLoading as LoadingState, LariModal as Modal } from '../../design-system/components';
import {
  ChunkingOptions,
  HybridSearchConfig,
  RagPolicy,
  defaultChunkingOptions,
  defaultHybridSearchConfig,
} from '../../types';
import { HybridSearchConfigFields } from './HybridSearchConfigFields';
import { ChunkingOptionsFields } from './ChunkingOptionsFields';
import { Button, Input } from 'antd';
import { LariStatusTag } from '../../design-system/components/LariStatusTag';
import { lariIcons } from '../../design-system/icons/lariIcons';
import { FileTextOutlined as FileText, LoadingOutlined as Loader2, SaveOutlined as Save } from '@ant-design/icons';

interface PolicyDraft {
  name: string;
  description: string;
  queryLogEnabled: boolean;
  hybridSearch: HybridSearchConfig;
  customizeHybridSearch: boolean;
  chunkingEnabled: boolean;
  chunking: ChunkingOptions;
}

const emptyPolicy: PolicyDraft = {
  name: '',
  description: '',
  queryLogEnabled: true,
  hybridSearch: defaultHybridSearchConfig,
  customizeHybridSearch: false,
  chunkingEnabled: false,
  chunking: defaultChunkingOptions,
};

const PolicyIcon = lariIcons.policy;

export default function RagPoliciesPanel({
  modules,
  onNotice,
  onError,
}: {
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
  const [editingPolicy, setEditingPolicy] = useState<RagPolicy | null>(null);
  const [draft, setDraft] = useState<PolicyDraft>(emptyPolicy);
  const [showEditor, setShowEditor] = useState(false);
  const [isLoading, setIsLoading] = useState(true);
  const [isSaving, setIsSaving] = useState(false);

  const loadPolicies = useCallback(async () => {
    const data = await requestJson('/api/admin/rag/policies') as RagPolicy[];
    setPolicies(data);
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
          customizeHybridSearch: true,
          chunkingEnabled: Boolean(policy.chunking),
          chunking: policy.chunking || defaultChunkingOptions,
        }
      : emptyPolicy);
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
            hybridSearch: draft.customizeHybridSearch ? draft.hybridSearch : null,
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
      onNotice(`Policy ${saved.name} saved.`);
    } catch (error) {
      onError(error instanceof Error ? error.message : 'Failed to save policy.');
    } finally {
      setIsSaving(false);
    }
  };

  const deletePolicy = async (policy: RagPolicy) => {
    if (!(await confirm(`Delete the policy ${policy.name}?`))) return;
    setIsSaving(true);
    onError(null);
    try {
      const response = await apiFetch(`/api/admin/rag/policies/${policy.id}`, {
        method: 'DELETE',
      });
      if (!response.ok) throw new Error('Could not delete the policy.');
      await loadPolicies();
      onNotice('Policy deleted.');
    } catch (error) {
      onError(error instanceof Error ? error.message : 'Failed to delete policy.');
    } finally {
      setIsSaving(false);
    }
  };

  if (isLoading) {
    return <LoadingState className="rag-loading" label="Loading RAG policies" />;
  }

  if (loadFailure.failure) {
    return <AdminLoadFailure error={loadFailure.failure.error} subject="RAG policies" onRetry={loadFailure.retry} />;
  }

  return (
    <>
      <div className="admin-stack">
        <EntityTable
          newLabel="New policy"
          onNew={() => beginPolicy()}
          items={policies}
          getKey={(policy) => policy.id}
          onEdit={(policy) => beginPolicy(policy)}
          onDelete={(policy) => deletePolicy(policy)}
          getRowLabel={(policy) => policy.name}
          searchPlaceholder="Search policies…"
          getSearchText={(policy) => `${policy.name} ${policy.description}`}
          emptyState={
            <EmptyState>Create your first RAG policy to reuse retrieval settings.</EmptyState>
          }
          columns={[
            {
              header: 'Policy',
              render: (policy) => (
                <div className="entity-table__title">
                  <span className="entity-card__icon"><PolicyIcon className="lari-u-font-size-16px" /></span>
                  <div>
                    <strong>{policy.name}</strong>
                    <small>{policy.description || 'No description'}</small>
                  </div>
                </div>
              ),
            },
            {
              header: 'Search modes',
              render: (policy) => [
                policy.hybridSearch.vectorEnabled && 'Vector',
                policy.hybridSearch.keywordEnabled && 'Keyword',
                policy.hybridSearch.graphEnabled && 'Graph',
              ].filter(Boolean).join(' + ') || '—',
            },
            {
              header: 'Query log',
              render: (policy) => (
                <LariStatusTag status={policy.queryLogEnabled ? 'Enabled' : 'Disabled'} />
              ),
            },
          ]}
        />
      </div>

      {showEditor && (
        <Modal
          title={editingPolicy ? 'Edit RAG policy' : 'New RAG policy'}
          subtitle={editingPolicy?.name || 'Reusable retrieval configuration template'}
          icon={<FileText className="lari-u-font-size-18px" />}
          onClose={() => setShowEditor(false)}
          wide
          footer={(
            <FormFooter
              onCancel={() => setShowEditor(false)}
              blockedReason={describeMissingFields([!draft.name.trim() && 'Name'])}
            >
              <Button
                type="primary"
                icon={isSaving ? <Loader2  className="spin lari-u-font-size-15px" /> : <Save className="lari-u-font-size-15px" />}
                disabled={isSaving || !draft.name.trim()}
                onClick={savePolicy}
              >
                Save policy
              </Button>
            </FormFooter>
          )}
        >
          <FormGrid columns={2}>
            <FormField label="Name" required>
              <Input
                autoFocus
                value={draft.name}
                onChange={(event) => setDraft({ ...draft, name: event.target.value })}
              />
            </FormField>
            <FormField label="Description">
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
            >Record the query log</FormCheckbox>
            <FormCheckbox
                checked={draft.customizeHybridSearch}
                onChange={(event) => setDraft({
                  ...draft,
                  customizeHybridSearch: event.target.checked,
                })}
            >Customize hybrid search</FormCheckbox>
          </FormGrid>

          {draft.customizeHybridSearch && (
            <LariFormSection title="Hybrid search">
              <HybridSearchConfigFields
                chatClients={chatClients}
                value={draft.hybridSearch}
                onChange={(patch) => setDraft({
                  ...draft,
                  hybridSearch: { ...draft.hybridSearch, ...patch },
                })}
              />
            </LariFormSection>
          )}

          <FormCheckbox
              checked={draft.chunkingEnabled}
              onChange={(event) => setDraft({
                ...draft,
                chunkingEnabled: event.target.checked,
              })}
          >Override import chunking defaults</FormCheckbox>
          {draft.chunkingEnabled && (
            <LariFormSection title="Chunking">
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







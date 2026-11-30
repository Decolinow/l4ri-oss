import React, { useCallback, useEffect, useState } from 'react';
import {
  LariFormField as FormField,
  LariFormGrid as FormGrid,
  LariFormFooter as FormFooter,
  describeMissingFields,
} from '../../design-system/components/LariForm';
import { useAuth } from '../../app/AuthContext';
import { useApiRequest } from '../../hooks/useApiRequest';
import { AdminLoadFailure, useLoadFailure } from '../admin/loadFailure';
import { useLariConfirm } from '../../design-system/hooks';
import { LariDataTable as EntityTable } from '../../design-system/components/LariDataTable';
import {
  LariEmptyState as EmptyState,
  LariFormSection,
  LariLoading as LoadingState,
  LariModal as Modal,
  LariMultiSelect as MultiSelect,
  LariSettingToggle,
} from '../../design-system/components';
import { AdminPrompt } from '../../types';
import { Button, Input, Tag, Tooltip } from 'antd';
import { LariStatusTag } from '../../design-system/components/LariStatusTag';
import {
  DeleteOutlined as Trash2,
  EditOutlined,
  LoadingOutlined as Loader2,
  SaveOutlined as Save,
} from '@ant-design/icons';

const BUILT_IN_HINT = 'Built-in: shared with every tenant, so it cannot be edited or deleted here.';

const emptyDraft = {
  key: '',
  displayName: '',
  description: '',
  content: '',
  tags: [] as string[],
  isEnabled: true,
};

/**
 * The tenant's prompt catalog (`/api/admin/prompts`): reusable templates that agents and other prompts include.
 * Shared (built-in) prompts are listed but cannot be edited or deleted here.
 */
export default function PromptsAdminPanel({
  onNotice,
  onError,
}: {
  onNotice: (message: string) => void;
  onError: (message: string | null) => void;
}) {
  const { apiFetch } = useAuth();
  const requestJson = useApiRequest();
  const loadFailure = useLoadFailure();
  const { confirm } = useLariConfirm();

  const [prompts, setPrompts] = useState<AdminPrompt[]>([]);
  const [editing, setEditing] = useState<AdminPrompt | null>(null);
  const [draft, setDraft] = useState(emptyDraft);
  const [isLoading, setIsLoading] = useState(true);
  const [isSaving, setIsSaving] = useState(false);
  const [showEditor, setShowEditor] = useState(false);

  const load = useCallback(async () => {
    setPrompts(await requestJson('/api/admin/prompts') as AdminPrompt[]);
  }, [requestJson]);

  useEffect(() => {
    setIsLoading(true);
    load()
      .catch(loadFailure.fail)
      .finally(() => setIsLoading(false));
  }, [load, loadFailure.attempt]);

  const beginEdit = (prompt?: AdminPrompt) => {
    setEditing(prompt ?? null);
    setDraft(prompt
      ? {
          key: prompt.key,
          displayName: prompt.displayName,
          description: prompt.description ?? '',
          content: prompt.content,
          tags: prompt.tags,
          isEnabled: prompt.isEnabled,
        }
      : emptyDraft);
    setShowEditor(true);
  };

  const closeEditor = () => setShowEditor(false);

  const save = async () => {
    setIsSaving(true);
    onError(null);
    try {
      const saved = await requestJson(
        editing ? `/api/admin/prompts/${encodeURIComponent(editing.key)}` : '/api/admin/prompts',
        {
          method: editing ? 'PUT' : 'POST',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify({
            key: draft.key.trim(),
            displayName: draft.displayName.trim(),
            description: draft.description.trim(),
            content: draft.content,
            ownerModule: editing?.ownerModule ?? 'prompts',
            tags: draft.tags,
            isEnabled: draft.isEnabled,
          }),
        }
      ) as AdminPrompt;
      await load();
      closeEditor();
      onNotice(`Prompt "${saved.key}" saved.`);
    } catch (error) {
      onError(error instanceof Error ? error.message : 'Failed to save the prompt.');
    } finally {
      setIsSaving(false);
    }
  };

  const remove = async (prompt: AdminPrompt) => {
    if (!(await confirm(`Delete the prompt "${prompt.key}"? Prompts and agents that include it will no longer find it.`))) return;
    setIsSaving(true);
    try {
      const response = await apiFetch(`/api/admin/prompts/${encodeURIComponent(prompt.key)}`, { method: 'DELETE' });
      if (!response.ok) throw new Error('Could not delete the prompt.');
      await load();
      setEditing(null);
      closeEditor();
      onNotice('Prompt deleted.');
    } catch (error) {
      onError(error instanceof Error ? error.message : 'Failed to delete the prompt.');
    } finally {
      setIsSaving(false);
    }
  };

  const tagOptions = Array.from(new Set([...prompts.flatMap((prompt) => prompt.tags || []), ...draft.tags]
    .map((tag) => tag.trim()).filter(Boolean)))
    .sort((left, right) => left.localeCompare(right))
    .map((tag) => ({ value: tag, label: tag }));

  if (isLoading) {
    return <LoadingState className="integration-loading" label="Loading prompts" />;
  }

  if (loadFailure.failure) {
    return <AdminLoadFailure error={loadFailure.failure.error} subject="Prompt catalog" onRetry={loadFailure.retry} />;
  }

  const missing = describeMissingFields([
    !draft.key.trim() && 'Key',
    !draft.content.trim() && 'Content',
  ]);

  return (
    <>
      <div className="integration-shell">
        <EntityTable
          newLabel="New prompt"
          onNew={() => beginEdit()}
          items={prompts}
          getKey={(prompt) => prompt.key}
          onSelect={(prompt) => {
            if (!prompt.isShared) beginEdit(prompt);
          }}
          rowActions={(prompt) => [
            {
              key: 'edit',
              label: 'Edit',
              icon: <EditOutlined />,
              primary: true,
              disabled: prompt.isShared,
              disabledReason: 'Built-in prompts are shared and cannot be edited.',
              onClick: () => beginEdit(prompt),
            },
            {
              key: 'delete',
              label: 'Delete',
              icon: <Trash2 />,
              danger: true,
              disabled: prompt.isShared,
              disabledReason: 'Built-in prompts are shared and cannot be deleted.',
              onClick: () => void remove(prompt),
            },
          ]}
          getRowLabel={(prompt) => prompt.key}
          searchPlaceholder="Search prompts…"
          getSearchText={(prompt) => `${prompt.key} ${prompt.displayName} ${prompt.description ?? ''} ${prompt.tags.join(' ')}`}
          emptyState={<EmptyState action={{ label: 'New prompt', onClick: () => beginEdit() }}>No prompts yet. Create one to reuse instructions.</EmptyState>}
          columns={[
            {
              header: 'Prompt',
              render: (prompt) => (
                <div className="entity-table__title">
                  <div>
                    <span className="catalog-title-row">
                      <strong>{prompt.displayName || prompt.key}</strong>
                      {prompt.isShared ? <Tooltip title={BUILT_IN_HINT}><Tag>Built-in</Tag></Tooltip> : null}
                    </span>
                    <div><small>{prompt.key}</small></div>
                  </div>
                </div>
              ),
            },
            { header: 'Description', kind: 'text', render: (prompt) => prompt.description || '—' },
            {
              header: 'Status',
              kind: 'status',
              render: (prompt) => <LariStatusTag status={prompt.isEnabled ? 'Enabled' : 'Disabled'} />,
            },
            { header: 'Version', kind: 'status', render: (prompt) => `v${prompt.version}` },
          ]}
        />
      </div>

      {showEditor && (
        <Modal
          title={editing ? editing.key : 'New prompt'}
          subtitle="Prompts are reusable text templates. Each save creates the next version of the prompt."
          onClose={closeEditor}
          footer={(
            <FormFooter
              onCancel={closeEditor}
              blockedReason={missing}
              danger={editing ? (
                <Button type="text" danger icon={<Trash2 className="lari-u-font-size-14px" />} onClick={() => void remove(editing)} aria-label="Delete prompt" title="Delete prompt">Delete</Button>
              ) : undefined}
              start={<small>{editing ? `Version ${editing.version}` : 'The prompt is available to agents after saving.'}</small>}
            >
              <Button
                type="primary"
                icon={isSaving ? <Loader2 className="spin lari-u-font-size-16px" /> : <Save className="lari-u-font-size-16px" />}
                onClick={() => void save()}
                disabled={isSaving || Boolean(missing)}
              >
                Save prompt
              </Button>
            </FormFooter>
          )}
        >
          <LariFormSection title="Basics">
            <FormGrid columns={2}>
              <FormField label="Key" required hint={editing ? 'Fixed once created.' : 'Lower case; used to include the prompt.'}>
                <Input
                  value={draft.key}
                  disabled={Boolean(editing)}
                  onChange={(event) => setDraft({ ...draft, key: event.target.value })}
                  placeholder="support.returns-reply"
                />
              </FormField>
              <FormField label="Display name">
                <Input
                  value={draft.displayName}
                  onChange={(event) => setDraft({ ...draft, displayName: event.target.value })}
                  placeholder="Returns reply"
                />
              </FormField>
              <FormField label="Description" span={2}>
                <Input
                  value={draft.description}
                  onChange={(event) => setDraft({ ...draft, description: event.target.value })}
                  placeholder="Tone and structure for replies about returns."
                />
              </FormField>
            </FormGrid>
          </LariFormSection>

          <LariFormSection title="Content">
            <FormGrid columns={1}>
              <FormField label="Content" required>
                <Input.TextArea
                  value={draft.content}
                  onChange={(event) => setDraft({ ...draft, content: event.target.value })}
                  spellCheck={false}
                  rows={10}
                />
              </FormField>
            </FormGrid>
          </LariFormSection>

          <LariFormSection title="Labels and availability">
            <FormGrid columns={2}>
              <FormField label="Tags">
                <MultiSelect
                  aria-label="Prompt tags"
                  placeholder="Select or add tags"
                  searchPlaceholder="Search or add a tag"
                  allowCustomValues
                  options={tagOptions}
                  value={draft.tags}
                  onChange={(tags) => setDraft({ ...draft, tags })}
                />
              </FormField>
            </FormGrid>
            <LariSettingToggle
              title="Enabled"
              description="A disabled prompt stays in the catalog but agents and other prompts cannot include it."
              checked={draft.isEnabled}
              onChange={(isEnabled) => setDraft({ ...draft, isEnabled })}
            />
          </LariFormSection>
        </Modal>
      )}
    </>
  );
}

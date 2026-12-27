import React, { useCallback, useEffect, useState } from 'react';
import { msg, t } from '../../i18n';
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
  LariClampedText,
  LariFormSection,
  LariModal as Modal,
  LariMultiSelect as MultiSelect,
  LariSettingToggle,
} from '../../design-system/components';
import { AdminPrompt } from '../../types';
import { PromptTimeWarning } from '../admin/PromptTimeWarning';
import { CatalogIdentifier, catalogDescription, catalogListHeader } from '../admin/catalogList';
import { Button, Input, Tag, Tooltip } from 'antd';
import { LariStatusTag } from '../../design-system/components/LariStatusTag';
import {
  DeleteOutlined as Trash2,
  EditOutlined,
  LoadingOutlined as Loader2,
  SaveOutlined as Save,
} from '@ant-design/icons';
import { LariPageSkeleton } from '../../design-system/components/LariPageSkeleton';
import '../touchTargets.css';

const BUILT_IN_HINT = msg('Built-in: shared with every organization, so it cannot be edited or deleted here.');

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
      onNotice(t('Prompt "{key}" saved.', { key: saved.key }));
    } catch (error) {
      onError(error instanceof Error ? error.message : t('Failed to save the prompt.'));
    } finally {
      setIsSaving(false);
    }
  };

  const remove = async (prompt: AdminPrompt) => {
    if (!(await confirm(t('Delete the prompt "{key}"? Prompts and agents that include it will no longer find it.', { key: prompt.key })))) return;
    setIsSaving(true);
    try {
      const response = await apiFetch(`/api/admin/prompts/${encodeURIComponent(prompt.key)}`, { method: 'DELETE' });
      if (!response.ok) throw new Error(t('Could not delete the prompt.'));
      await load();
      setEditing(null);
      closeEditor();
      onNotice(t('Prompt deleted.'));
    } catch (error) {
      onError(error instanceof Error ? error.message : t('Failed to delete the prompt.'));
    } finally {
      setIsSaving(false);
    }
  };

  const tagOptions = Array.from(new Set([...prompts.flatMap((prompt) => prompt.tags || []), ...draft.tags]
    .map((tag) => tag.trim()).filter(Boolean)))
    .sort((left, right) => left.localeCompare(right))
    .map((tag) => ({ value: tag, label: tag }));

  if (isLoading) {
    return <LariPageSkeleton label={t('Loading prompts')} rows={6} card />;
  }

  if (loadFailure.failure) {
    return <AdminLoadFailure error={loadFailure.failure.error} subject={t('Prompt catalog')} onRetry={loadFailure.retry} />;
  }

  const missing = describeMissingFields([
    !draft.key.trim() && t('Key'),
    !draft.content.trim() && t('Content'),
  ]);

  return (
    <>
      <div className="integration-shell">
        <EntityTable
          newLabel={t('New prompt')}
          onNew={() => beginEdit()}
          items={prompts}
          getKey={(prompt) => prompt.key}
          onSelect={(prompt) => {
            if (!prompt.isShared) beginEdit(prompt);
          }}
          rowActions={(prompt) => [
            {
              key: 'edit',
              label: t('Edit'),
              icon: <EditOutlined aria-hidden />,
              primary: true,
              disabled: prompt.isShared,
              disabledReason: t('Built-in prompts are shared and cannot be edited.'),
              onClick: () => beginEdit(prompt),
            },
            {
              key: 'delete',
              label: t('Delete'),
              icon: <Trash2 aria-hidden />,
              danger: true,
              disabled: prompt.isShared,
              disabledReason: t('Built-in prompts are shared and cannot be deleted.'),
              onClick: () => void remove(prompt),
            },
          ]}
          getRowLabel={(prompt) => t(prompt.displayName || prompt.key)}
          {...catalogListHeader<AdminPrompt>({
            noun: t('prompts'),
            searchText: (prompt) => `${prompt.key} ${prompt.displayName} ${prompt.description ?? ''} ${t(prompt.displayName)} ${t(prompt.description ?? '')} ${prompt.tags.join(' ')}`,
            isEnabled: (prompt) => prompt.isEnabled,
            nameColumn: t('Prompt'),
          })}
          itemNounSingular={t('prompt')}
          expandedRow={(prompt) => <CatalogIdentifier label={t('Key')} value={prompt.key} />}
          emptyState={<EmptyState action={{ label: t('New prompt'), onClick: () => beginEdit() }}>{t('No prompts yet. Create one to reuse instructions.')}</EmptyState>}
          columns={[
            {
              header: t('Prompt'),
              sortValue: (prompt) => t(prompt.displayName || prompt.key),
              render: (prompt) => (
                <div className="entity-table__title">
                  <div>
                    <span className="catalog-title-row">
                      <strong>{t(prompt.displayName || prompt.key)}</strong>
                      {prompt.isShared ? <Tooltip title={t(BUILT_IN_HINT)}><Tag>{t('Built-in')}</Tag></Tooltip> : null}
                    </span>
                  </div>
                </div>
              ),
            },
            { header: t('Description'), kind: 'text', render: (prompt) => <LariClampedText text={catalogDescription(prompt.description)} lines={3} maxWidth={420} /> },
            {
              header: t('Status'),
              kind: 'status',
              sortValue: (prompt) => (prompt.isEnabled ? 1 : 0),
              render: (prompt) => <LariStatusTag status={prompt.isEnabled ? 'Enabled' : 'Disabled'} />,
            },
            { header: t('Version'), kind: 'status', render: (prompt) => `v${prompt.version}` },
          ]}
        />
      </div>

      {showEditor && (
        <Modal
          title={editing ? editing.key : t('New prompt')}
          subtitle={t('Prompts are reusable text templates. Each save creates the next version of the prompt.')}
          onClose={closeEditor}
          footer={(
            <FormFooter
              onCancel={closeEditor}
              blockedReason={missing}
              danger={editing ? (
                <Button type="text" danger icon={<Trash2 aria-hidden className="lari-u-font-size-14px" />} onClick={() => void remove(editing)} aria-label={t('Delete prompt')} title={t('Delete prompt')}>{t('Delete')}</Button>
              ) : undefined}
              start={<small>{editing ? t('Version {version}', { version: editing.version }) : t('The prompt is available to agents after saving.')}</small>}
            >
              <Button
                type="primary"
                icon={isSaving ? <Loader2 aria-hidden className="spin lari-u-font-size-16px" /> : <Save aria-hidden className="lari-u-font-size-16px" />}
                onClick={() => void save()}
                disabled={isSaving || Boolean(missing)}
              >
                {t('Save prompt')}
              </Button>
            </FormFooter>
          )}
        >
          <LariFormSection title={t('Basics')}>
            <FormGrid columns={2}>
              <FormField label={t('Key')} required hint={editing ? t('Fixed once created.') : t('Lower case; used to include the prompt.')}>
                <Input
                  value={draft.key}
                  disabled={Boolean(editing)}
                  onChange={(event) => setDraft({ ...draft, key: event.target.value })}
                  placeholder="support.returns-reply"
                />
              </FormField>
              <FormField label={t('Display name')}>
                <Input
                  value={draft.displayName}
                  onChange={(event) => setDraft({ ...draft, displayName: event.target.value })}
                  placeholder={t('Returns reply')}
                />
              </FormField>
              <FormField label={t('Description')} span={2}>
                <Input
                  value={draft.description}
                  onChange={(event) => setDraft({ ...draft, description: event.target.value })}
                  placeholder={t('Tone and structure for replies about returns.')}
                />
              </FormField>
            </FormGrid>
          </LariFormSection>

          <LariFormSection title={t('Content')}>
            <FormGrid columns={1}>
              <FormField label={t('Content')} required>
                <Input.TextArea
                  value={draft.content}
                  onChange={(event) => setDraft({ ...draft, content: event.target.value })}
                  spellCheck={false}
                  rows={10}
                />
              </FormField>
              <PromptTimeWarning prompt={draft.content} />
            </FormGrid>
          </LariFormSection>

          <LariFormSection title={t('Labels and availability')}>
            <FormGrid columns={2}>
              <FormField label={t('Tags')}>
                <MultiSelect
                  aria-label={t('Prompt tags')}
                  placeholder={t('Select or add tags')}
                  searchPlaceholder={t('Search or add a tag')}
                  allowCustomValues
                  options={tagOptions}
                  value={draft.tags}
                  onChange={(tags) => setDraft({ ...draft, tags })}
                />
              </FormField>
            </FormGrid>
            <LariSettingToggle
              title={t('Enabled')}
              description={t('A disabled prompt stays in the catalog but agents and other prompts cannot include it.')}
              checked={draft.isEnabled}
              onChange={(isEnabled) => setDraft({ ...draft, isEnabled })}
            />
          </LariFormSection>
        </Modal>
      )}
    </>
  );
}

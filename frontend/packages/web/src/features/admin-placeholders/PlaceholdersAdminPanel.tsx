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
  LariAdminCard as AdminCard,
  LariEmptyState as EmptyState,
  LariFormSelect as FormSelect,
  LariModal as Modal,
} from '../../design-system/components';
import {
  AdminPlaceholder,
  AdminPlaceholderCatalog,
  AdminReadOnlyPlaceholder,
  PlaceholderSourceKind,
} from '../../types';
import { Button, Input, Select, Typography } from 'antd';
import type { AdminTool } from '../../types';
import { jsonObjectError } from '../../utils/jsonText';
import { LariStatusTag } from '../../design-system/components/LariStatusTag';
import { humanize } from '../../utils/labels';
import { LoadingOutlined as Loader2, SaveOutlined as Save, DeleteOutlined as Trash2 } from '@ant-design/icons';
import { lariIcons } from '../../design-system/icons/lariIcons';
import { LariPageSkeleton } from '../../design-system/components/LariPageSkeleton';
import { msg, t } from '../../i18n';

const Braces = lariIcons.code;

/** The placeholder kinds in words; an unknown one is humanized. */
const SOURCE_LABELS: Record<string, string> = {
  Fixed: msg('Fixed'),
  EnvironmentVariable: msg('Environment variable'),
  ToolResult: msg('Tool result'),
  System: msg('System'),
  Module: msg('Module'),
  Runtime: msg('Runtime'),
};
const sourceLabel = (source: string) => (SOURCE_LABELS[source] ? t(SOURCE_LABELS[source]) : humanize(source));

const emptyDraft = {
  name: '',
  description: '',
  source: 'Fixed' as PlaceholderSourceKind,
  value: '',
  toolName: '',
  toolArguments: '{}',
  defaultValue: '',
};

export default function PlaceholdersAdminPanel({
  onNotice,
  onError,
}: {
  onNotice: (message: string) => void;
  onError: (message: string | null) => void;
}) {
  const { apiFetch } = useAuth();
  const [placeholders, setPlaceholders] = useState<AdminPlaceholder[]>([]);
  const [systemPlaceholders, setSystemPlaceholders] = useState<AdminReadOnlyPlaceholder[]>([]);
  const [runtimePlaceholders, setRuntimePlaceholders] = useState<AdminReadOnlyPlaceholder[]>([]);
  const [editing, setEditing] = useState<AdminPlaceholder | null>(null);
  const [draft, setDraft] = useState(emptyDraft);
  const [isLoading, setIsLoading] = useState(true);
  const [isSaving, setIsSaving] = useState(false);
  const [isCreating, setIsCreating] = useState(false);
  const [showEditor, setShowEditor] = useState(false);

  const requestJson = useApiRequest();
  const loadFailure = useLoadFailure();
  const { confirm } = useLariConfirm();
  // The tool list is optional: without it the tool name is typed instead of chosen.
  const [toolNames, setToolNames] = useState<string[] | null>(null);

  useEffect(() => {
    requestJson('/api/admin/tools')
      .then((tools: AdminTool[]) => setToolNames(Array.isArray(tools) ? tools.map((tool) => tool.name).sort() : null))
      .catch(() => setToolNames(null));
  }, [requestJson]);

  const load = useCallback(async () => {
    const catalog = await requestJson('/api/admin/placeholders/catalog') as AdminPlaceholderCatalog;
    setPlaceholders(catalog.registered);
    setSystemPlaceholders(catalog.system);
    setRuntimePlaceholders(catalog.runtime);
  }, [requestJson]);

  useEffect(() => {
    setIsLoading(true);
    load()
      .catch(loadFailure.fail)
      .finally(() => setIsLoading(false));
  }, [load, onError, loadFailure.attempt]);

  const beginEdit = (placeholder?: AdminPlaceholder) => {
    setIsCreating(!placeholder);
    setEditing(placeholder || null);
    setDraft(placeholder
      ? {
          name: placeholder.name,
          description: placeholder.description || '',
          source: placeholder.source,
          value: placeholder.value || '',
          toolName: placeholder.toolName || '',
          toolArguments: placeholder.toolArguments || '{}',
          defaultValue: placeholder.defaultValue || '',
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
        editing
          ? `/api/admin/placeholders/${encodeURIComponent(editing.name)}`
          : '/api/admin/placeholders',
        {
          method: editing ? 'PUT' : 'POST',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify({
            name: draft.name.trim(),
            description: draft.description.trim() || null,
            source: draft.source,
            value: draft.source === 'ToolResult' ? null : draft.value.trim() || null,
            toolName: draft.source === 'ToolResult' ? draft.toolName.trim() || null : null,
            toolArguments: draft.source === 'ToolResult' ? draft.toolArguments.trim() || '{}' : '{}',
            defaultValue: draft.defaultValue.trim() || null,
          }),
        }
      ) as AdminPlaceholder;
      await load();
      beginEdit(saved);
      closeEditor();
      onNotice(t('Placeholder {token} saved.', { token: `\${{${saved.name}}}` }));
    } catch (error) {
      onError(error instanceof Error ? error.message : t('Failed to save placeholder.'));
    } finally {
      setIsSaving(false);
    }
  };

  const remove = async (placeholder: AdminPlaceholder) => {
    if (!(await confirm(t('Delete the placeholder {token}?', { token: `\${{${placeholder.name}}}` })))) return;
    setIsSaving(true);
    try {
      const response = await apiFetch(
        `/api/admin/placeholders/${encodeURIComponent(placeholder.name)}`,
        { method: 'DELETE' }
      );
      if (!response.ok) throw new Error(t('Could not delete the placeholder.'));
      await load();
      setEditing(null);
      closeEditor();
      onNotice(t('Placeholder deleted.'));
    } catch (error) {
      onError(error instanceof Error ? error.message : t('Failed to delete placeholder.'));
    } finally {
      setIsSaving(false);
    }
  };

  if (isLoading) {
    return <LariPageSkeleton label={t('Loading placeholders')} rows={6} card />;
  }

  if (loadFailure.failure) {
    return <AdminLoadFailure error={loadFailure.failure.error} subject={t('Placeholders')} onRetry={loadFailure.retry} />;
  }

  const availablePlaceholders = [...systemPlaceholders, ...runtimePlaceholders];
  const toolArgumentsError = draft.source === 'ToolResult' ? jsonObjectError(draft.toolArguments, t('Arguments')) : null;

  return (
    <>
      <div className="integration-shell">
        <AdminCard
          className="placeholders-card"
          eyebrow={t('Runtime catalog')}
          title={t('Available placeholders ({count})', { count: availablePlaceholders.length })}
          description={t('These placeholders are supplied by the platform or enabled modules. They are available for prompt composition and are intentionally read-only.')}
        >
          <EntityTable
            items={availablePlaceholders}
            getKey={(placeholder) => `${placeholder.source}:${placeholder.name}`}
            searchPlaceholder={t('Search available placeholders…')}
            getSearchText={(placeholder) => `${placeholder.name} ${placeholder.ownerModule} ${placeholder.description} ${t(placeholder.description ?? '')}`}
            emptyState={<EmptyState>{t('No built-in placeholders are currently available.')}</EmptyState>}
            columns={[
              {
                header: t('Placeholder'),
                render: (placeholder) => (
                  <code className="placeholder-token">{`\${{${placeholder.name}}}`}</code>
                ),
              },
              {
                header: t('Type'),
                render: (placeholder) => (
                  <LariStatusTag status={placeholder.source} labels={{ [placeholder.source]: sourceLabel(placeholder.source) }} toneMap={{ System: 'info' }} />
                ),
              },
              {
                header: t('Module'),
                render: (placeholder) => t(placeholder.ownerModule ?? ''),
              },
              {
                header: t('Description'),
                render: (placeholder) => <Typography.Text>{t(placeholder.description ?? '')}</Typography.Text>,
              },
            ]}
          />
        </AdminCard>

        <AdminCard
          className="placeholders-card"
          eyebrow={t('Organization configuration')}
          title={t('Custom placeholders')}
          description={t('Organization-specific placeholders can be created and edited here.')}
        >
        <EntityTable
          newLabel={t('New placeholder')}
          onNew={() => beginEdit()}
          items={placeholders}
          getKey={(placeholder) => placeholder.name}
          onEdit={(placeholder) => beginEdit(placeholder)}
          onDelete={(placeholder) => remove(placeholder)}
          getRowLabel={(placeholder) => placeholder.name}
          canDelete={(placeholder) => !placeholder.isShared}
          searchPlaceholder={t('Search placeholders…')}
          getSearchText={(placeholder) => `${placeholder.name} ${placeholder.source}`}
          emptyState={(
            <EmptyState>
              {t('No placeholders configured for this organization. Built-in system and module placeholders are listed above.')}
            </EmptyState>
          )}
          columns={[
            {
              header: t('Placeholder'),
              render: (placeholder) => (
                <code className="placeholder-token">{`\${{${placeholder.name}}}`}</code>
              ),
            },
            {
              header: t('Source'),
              render: (placeholder) => placeholder.isShared ? t('Shared') : sourceLabel(placeholder.source),
            },
          ]}
        />
        </AdminCard>

      </div>

      {showEditor && (
        <Modal
          title={editing ? `\${{${editing.name}}}` : t('New placeholder')}
          subtitle={(
            <>
              {t('Use {token} in the system prompt, user input, or tool results for automatic substitution.', {
                // eslint-disable-next-line no-template-curly-in-string
                token: '${{name}}',
              })}
            </>
          )}
          icon={<Braces aria-hidden className="lari-u-font-size-18px" />}
          onClose={closeEditor}
          footer={editing?.isShared ? undefined : (
            <FormFooter
              onCancel={closeEditor}
              blockedReason={describeMissingFields([
                !draft.name.trim() && t('Name'),
                draft.source === 'ToolResult' && !draft.toolName.trim() && t('Tool'),
              ])}
              danger={editing ? (
                <Button
                  type="text"
                  danger
                  icon={<Trash2 aria-hidden className="lari-u-font-size-14px" />}
                  onClick={() => remove(editing)}
                  aria-label={t('Delete placeholder')}
                  title={t('Delete placeholder')}
                >
                  {t('Delete')}
                </Button>
              ) : undefined}
              start={(
                <small>
                  {editing
                    ? `\${{${editing.name}}}`
                    : t('The placeholder will become available after saving.')}
                </small>
              )}
            >
              <Button
                type="primary"
                icon={isSaving
                  ? <Loader2 aria-hidden  className="spin lari-u-font-size-16px" />
                  : <Save aria-hidden className="lari-u-font-size-16px" />}
                onClick={save}
                disabled={
                  isSaving
                  || !draft.name.trim()
                  || (draft.source === 'ToolResult'
                    ? !draft.toolName.trim() || toolArgumentsError !== null
                    : false)
                }
              >
                {t('Save placeholder')}
              </Button>
            </FormFooter>
)}
        >
          {editing?.isShared ? (
            <FormGrid columns={2}>
              <FormField label={t('Name')}>
                <Input value={editing.name} disabled />
              </FormField>
              <FormField label={t('Source')}>
                <Input value={sourceLabel(editing.source)} disabled />
              </FormField>
              <FormField label={t('Description')} span={2}>
                <Input value={t(editing.description || '—')} disabled />
              </FormField>
              <FormField label={t('Default value')} span={2}>
                <Input value={editing.defaultValue || '—'} disabled />
              </FormField>
            </FormGrid>
          ) : (
            <FormGrid columns={2}>
              <FormField label={t('Name')} required>
                <Input
                  value={draft.name}
                  disabled={!isCreating}
                  onChange={(event) => setDraft({ ...draft, name: event.target.value })}
                  placeholder="orgName"
                />
              </FormField>
              <FormField label={t('Source')}>
                <FormSelect
                  aria-label={t('Source')}
                  value={draft.source}
                  onChange={(event) => setDraft({
                    ...draft,
                    source: event.target.value as PlaceholderSourceKind,
                  })}
                >
                  <option value="Fixed">{t('Fixed text')}</option>
                  <option value="EnvironmentVariable">{t('Environment variable')}</option>
                  <option value="ToolResult">{t('Tool result')}</option>
                </FormSelect>
              </FormField>
              <FormField label={t('Description')} span={2}>
                <Input
                  value={draft.description}
                  onChange={(event) => setDraft({
                    ...draft,
                    description: event.target.value,
                  })}
                  placeholder={t('What this placeholder is used for')}
                />
              </FormField>

              {draft.source !== 'ToolResult' ? (
                <FormField
                  label={draft.source === 'Fixed' ? t('Fixed value') : t('Environment variable name')}
                  span={2}
                >
                  <Input
                    value={draft.value}
                    onChange={(event) => setDraft({
                      ...draft,
                      value: event.target.value,
                    })}
                    placeholder={draft.source === 'Fixed' ? 'Acme Corp' : 'ORG_NAME'}
                  />
                </FormField>
              ) : (
                <>
                  <FormField label={t('Tool')} span={2} required>
                    {toolNames && toolNames.length > 0 ? (
                      <Select
                        aria-label={t('Tool')}
                        showSearch
                        virtual={false}
                        className="lari-u-width-100-percent"
                        placeholder={t('Select a tool')}
                        value={draft.toolName || undefined}
                        options={(draft.toolName && !toolNames.includes(draft.toolName)
                          ? [draft.toolName, ...toolNames]
                          : toolNames).map((name) => ({ value: name, label: name }))}
                        onChange={(toolName) => setDraft({ ...draft, toolName })}
                      />
                    ) : (
                      <Input
                        value={draft.toolName}
                        onChange={(event) => setDraft({
                          ...draft,
                          toolName: event.target.value,
                        })}
                        placeholder="get_greeting"
                      />
                    )}
                  </FormField>
                  <FormField label={t('Arguments (JSON)')} span={2} hint={t('A JSON object with the tool arguments.')} error={toolArgumentsError ?? undefined}>
                    <Input.TextArea
                      value={draft.toolArguments}
                      onChange={(event) => setDraft({
                        ...draft,
                        toolArguments: event.target.value,
                      })}
                      spellCheck={false}
                      rows={4}
                    />
                  </FormField>
                </>
              )}

              <FormField label={t('Default value (fallback)')} span={2}>
                <Input
                  value={draft.defaultValue}
                  onChange={(event) => setDraft({
                    ...draft,
                    defaultValue: event.target.value,
                  })}
                  placeholder={t('Used when resolution fails')}
                />
              </FormField>
            </FormGrid>
          )}
        </Modal>
      )}
    </>
  );
}

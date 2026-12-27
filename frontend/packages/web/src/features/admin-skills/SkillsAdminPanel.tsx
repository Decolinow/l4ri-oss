import React, { useCallback, useEffect, useState } from 'react';
import { msg, t, tn } from '../../i18n';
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
  LariAlert,
  LariEmptyState as EmptyState,
  LariClampedText,
  LariFormSection,
  LariModal as Modal,
  LariMultiSelect as MultiSelect,
  LariSettingToggle,
  LariStatusTag,
} from '../../design-system/components';
import { AdminSkill, AdminTool, SkillImportResult } from '../../types';
import { Button, Input, Popover, Tag, Tooltip, Upload as AntUpload } from 'antd';
import {
  DownloadOutlined as Download, EditOutlined, LoadingOutlined as Loader2, SaveOutlined as Save, DeleteOutlined as Trash2, UploadOutlined as Upload } from '@ant-design/icons';
import { CatalogIdentifier, catalogDescription, catalogListHeader } from '../admin/catalogList';
import { LariPageSkeleton } from '../../design-system/components/LariPageSkeleton';
import '../touchTargets.css';

const BUILT_IN_HINT = msg('Built-in: shared with every organization, so it cannot be edited or deleted here.');

/** What the server said is wrong, or the fallback when the body says nothing. */
async function serverMessage(response: Response, fallback: string): Promise<string> {
  const problem = await Promise.resolve().then(() => response.json()).catch(() => null) as { message?: string; detail?: string; title?: string } | null;
  return problem?.message || problem?.detail || problem?.title || fallback;
}

const emptyDraft = {
  key: '',
  displayName: '',
  description: '',
  instructions: '',
  allowedTools: [] as string[],
  ownerModule: 'skills',
  tags: [] as string[],
  isEnabled: true,
};

export default function SkillsAdminPanel({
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

  const [skills, setSkills] = useState<AdminSkill[]>([]);
  const [tools, setTools] = useState<AdminTool[]>([]);
  const [editing, setEditing] = useState<AdminSkill | null>(null);
  const [draft, setDraft] = useState(emptyDraft);
  const [isLoading, setIsLoading] = useState(true);
  const [isSaving, setIsSaving] = useState(false);
  const [isCreating, setIsCreating] = useState(false);
  const [showEditor, setShowEditor] = useState(false);
  const [isImporting, setIsImporting] = useState(false);
  const [importResults, setImportResults] = useState<SkillImportResult[] | null>(null);

  const load = useCallback(async () => {
    const [data, toolData] = await Promise.all([
      requestJson('/api/admin/skills'),
      requestJson('/api/admin/tools').catch(() => []),
    ]);
    setSkills(data);
    setTools(toolData as AdminTool[]);
  }, [requestJson]);

  useEffect(() => {
    setIsLoading(true);
    load()
      .catch(loadFailure.fail)
      .finally(() => setIsLoading(false));
  }, [load, onError, loadFailure.attempt]);

  const beginEdit = (skill?: AdminSkill) => {
    setIsCreating(!skill);
    setEditing(skill || null);
    setDraft(skill
      ? {
          key: skill.key,
          displayName: skill.displayName,
          description: skill.description,
          instructions: skill.instructions,
          allowedTools: skill.allowedTools,
          ownerModule: skill.ownerModule,
          tags: skill.tags,
          isEnabled: skill.isEnabled,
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
        editing ? `/api/admin/skills/${encodeURIComponent(editing.key)}` : '/api/admin/skills',
        {
          method: editing ? 'PUT' : 'POST',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify({
            key: draft.key.trim(),
            displayName: draft.displayName.trim(),
            description: draft.description.trim(),
            instructions: draft.instructions.trim(),
            allowedTools: draft.allowedTools,
            ownerModule: draft.ownerModule.trim() || 'skills',
            tags: draft.tags,
            isEnabled: draft.isEnabled,
          }),
        }
      ) as AdminSkill;
      await load();
      beginEdit(saved);
      closeEditor();
      onNotice(t('Skill "{key}" saved.', { key: saved.key }));
    } catch (error) {
      onError(error instanceof Error ? error.message : t('Failed to save skill.'));
    } finally {
      setIsSaving(false);
    }
  };

  const remove = async (skill: AdminSkill) => {
    if (!(await confirm(t('Delete the skill "{name}"? Agents that use it lose its instructions and tools.', { name: t(skill.displayName || skill.key) })))) return;
    setIsSaving(true);
    try {
      const response = await apiFetch(`/api/admin/skills/${encodeURIComponent(skill.key)}`, { method: 'DELETE' });
      if (!response.ok) throw new Error(await serverMessage(response, t('Could not delete the skill.')));
      await load();
      setEditing(null);
      closeEditor();
      onNotice(t('Skill deleted.'));
    } catch (error) {
      onError(error instanceof Error ? error.message : t('Failed to delete skill.'));
    } finally {
      setIsSaving(false);
    }
  };

  const exportSkill = async (skill: AdminSkill) => {
    try {
      const response = await apiFetch(`/api/admin/skills/${encodeURIComponent(skill.key)}/export`);
      if (!response.ok) throw new Error(await serverMessage(response, t('Could not export the skill.')));
      const blob = await response.blob();
      const url = URL.createObjectURL(blob);
      const link = document.createElement('a');
      link.href = url;
      link.download = `${skill.key}.md`;
      document.body.appendChild(link);
      link.click();
      link.remove();
      URL.revokeObjectURL(url);
    } catch (error) {
      onError(error instanceof Error ? error.message : t('Failed to export the skill.'));
    }
  };

  const importFiles = async (files: File[] | FileList | null) => {
    if (!files || files.length === 0) return;
    setIsImporting(true);
    onError(null);
    setImportResults(null);
    try {
      const formData = new FormData();
      Array.from(files).forEach((file) => formData.append('files', file));
      const response = await apiFetch('/api/admin/skills/import', { method: 'POST', body: formData });
      const results = await response.json().catch(() => []) as SkillImportResult[];
      if (!response.ok) throw new Error(t('Could not import the selected files.'));
      setImportResults(results);
      const succeeded = results.filter((result) => result.success).length;
      await load();
      onNotice(tn(results.length, 'Imported {succeeded} of {count} skill file.', 'Imported {succeeded} of {count} skill files.', { succeeded, count: results.length }));
    } catch (error) {
      onError(error instanceof Error ? error.message : t('Failed to import skills.'));
    } finally {
      setIsImporting(false);
    }
  };

  const allowedToolValues = draft.allowedTools;
  const allowedToolOptions = Array.from(new Set([
    ...tools.map((tool) => tool.name),
    ...allowedToolValues,
  ])).map((value) => {
    const tool = tools.find((candidate) => candidate.name === value);
    return {
      value,
      label: tool?.displayName || value,
      searchText: `${value} ${tool?.displayName || ''} ${tool?.description || ''}`,
    };
  });
  const skillTagOptions = Array.from(new Set([
    ...skills.flatMap((skill) => skill.tags || []),
    ...draft.tags,
  ].map((tag) => tag.trim()).filter(Boolean)))
    .sort((left, right) => left.localeCompare(right))
    .map((tag) => ({ value: tag, label: tag }));

  /** How many tools a row grants; the count opens the list of their display names. */
  const renderTools = (names: string[]) => {
    if (names.length === 0) return '—';
    const label = (name: string) => tools.find((tool) => tool.name === name)?.displayName || name;
    return (
      <Popover
        trigger="click"
        content={<ul className="catalog-import-results">{names.map((name) => <li key={name} title={name}>{label(name)}</li>)}</ul>}
      >
        {/* The row opens the editor on click, so the click stays here. */}
        <Button type="link" size="small" aria-haspopup="dialog" onClick={(event) => event.stopPropagation()}>
          {tn(names.length, '{count} tool', '{count} tools')}
        </Button>
      </Popover>
    );
  };

  if (isLoading) {
    return <LariPageSkeleton label={t('Loading skills')} rows={6} card />;
  }

  if (loadFailure.failure) {
    return <AdminLoadFailure error={loadFailure.failure.error} subject={t('Skills')} onRetry={loadFailure.retry} />;
  }

  return (
    <>
      <div className="integration-shell">
        {importResults && (
          <LariAlert
            tone={importResults.every((result) => result.success) ? 'success' : 'warning'}
            heading={t('Import result')}
            onDismiss={() => setImportResults(null)}
          >
            <ul className="catalog-import-results">
              {importResults.map((result) => (
                <li key={result.fileName}>
                  {result.fileName}: {result.success ? t('imported as "{key}"', { key: String(result.key) }) : result.error}
                </li>
              ))}
            </ul>
          </LariAlert>
        )}
        <EntityTable
          newLabel={t('New skill')}
          onNew={() => beginEdit()}
          toolbarExtra={(
            <AntUpload
              multiple
              accept=".md,text/markdown"
              showUploadList={false}
              beforeUpload={(file: File) => {
                void importFiles([file]);
                return false;
              }}
              disabled={isImporting}
            >
              <Button
                icon={isImporting ? <Loader2 aria-hidden  className="spin lari-u-font-size-16px" /> : <Upload aria-hidden className="lari-u-font-size-16px" />}
                disabled={isImporting}
              >
                {t('Import skill')}
              </Button>
            </AntUpload>
          )}
          items={skills}
          getKey={(skill) => skill.key}
          onSelect={(skill) => {
            if (!skill.isShared) beginEdit(skill);
          }}
          getRowLabel={(skill) => t(skill.displayName || skill.key)}
          rowActions={(skill) => [
            {
              key: 'edit',
              label: t('Edit'),
              icon: <EditOutlined aria-hidden />,
              primary: true,
              disabled: skill.isShared,
              disabledReason: t('Built-in skills are shared and cannot be edited.'),
              onClick: () => beginEdit(skill),
            },
            { key: 'export', label: t('Export as SKILL.md'), icon: <Download aria-hidden className="lari-u-font-size-16px" />, onClick: () => void exportSkill(skill) },
            {
              key: 'delete',
              label: t('Delete'),
              icon: <Trash2 aria-hidden className="lari-u-font-size-14px" />,
              danger: true,
              disabled: skill.isShared,
              disabledReason: t('Built-in skills are shared and cannot be deleted.'),
              onClick: () => void remove(skill),
            },
          ]}
          {...catalogListHeader<AdminSkill>({
            noun: t('skills'),
            searchText: (skill) => `${skill.key} ${skill.displayName} ${skill.description} ${t(skill.displayName)} ${t(skill.description)}`,
            isEnabled: (skill) => skill.isEnabled,
            nameColumn: t('Skill'),
          })}
          itemNounSingular={t('skill')}
          expandedRow={(skill) => <CatalogIdentifier label={t('Key')} value={skill.key} />}
          emptyState={(
            <EmptyState action={{ label: t('New skill'), onClick: () => beginEdit() }}>
              {t('No skills yet. Create one or import a skill file.')}
            </EmptyState>
          )}
          columns={[
            {
              header: t('Skill'),
              sortValue: (skill) => t(skill.displayName || skill.key),
              render: (skill) => (
                <div className="entity-table__title">
                  <div>
                    <span className="catalog-title-row">
                      <strong>{t(skill.displayName || skill.key)}</strong>
                      {skill.isShared ? <Tooltip title={t(BUILT_IN_HINT)}><Tag>{t('Built-in')}</Tag></Tooltip> : null}
                    </span>
                  </div>
                </div>
              ),
            },
            { header: t('Description'), kind: 'text', minWidth: 320, render: (skill) => <LariClampedText text={catalogDescription(skill.description)} lines={3} maxWidth={420} /> },
            {
              header: t('Tools granted'),
              render: (skill) => renderTools(skill.allowedTools),
            },
            {
              header: t('Status'),
              kind: 'status',
              sortValue: (skill) => (skill.isEnabled ? 1 : 0),
              render: (skill) => <LariStatusTag status={skill.isEnabled ? 'Enabled' : 'Disabled'} />,
            },
            { header: t('Version'), kind: 'status', render: (skill) => `v${skill.version}` },
          ]}
        />
      </div>

      {showEditor && (
        <Modal
          title={editing ? t(editing.displayName || editing.key) : t('New skill')}
          subtitle={t('A skill is a set of instructions an agent reads when a request matches it. While it is in use, the agent can also use the tools listed below.')}
          onClose={closeEditor}
          footer={(
            <FormFooter onCancel={closeEditor}
              blockedReason={describeMissingFields([
                !draft.key.trim() && t('Key'),
                !draft.description.trim() && t('Description'),
                !draft.instructions.trim() && t('Instructions'),
              ])}
              danger={editing ? (
                <Button type="text" danger icon={<Trash2 aria-hidden className="lari-u-font-size-14px" />} onClick={() => remove(editing)} aria-label={t('Delete skill')} title={t('Delete skill')}>{t('Delete')}</Button>
              ) : undefined}
              start={<><small>
                  {editing ? t('Version {version}', { version: editing.version }) : t('The skill becomes available to bound agents after saving.')}
                </small></>}
            >
              <Button
                type="primary"
                icon={isSaving ? <Loader2 aria-hidden  className="spin lari-u-font-size-16px" /> : <Save aria-hidden className="lari-u-font-size-16px" />}
                onClick={save}
                disabled={isSaving || !draft.key.trim() || !draft.description.trim() || !draft.instructions.trim()}
              >
                {t('Save skill')}
              </Button>
            </FormFooter>
          )}
        >
          <LariFormSection title={t('Basics')}>
            <FormGrid columns={2}>
              <FormField label={t('Key')} required hint={isCreating ? t('Short id used in files and settings. It cannot be changed later.') : undefined}>
                <Input
                  value={draft.key}
                  disabled={!isCreating}
                  onChange={(event) => setDraft({ ...draft, key: event.target.value })}
                  placeholder="finance.reconcile-bank-statement"
                />
              </FormField>
              <FormField label={t('Display name')}>
                <Input
                  value={draft.displayName}
                  onChange={(event) => setDraft({ ...draft, displayName: event.target.value })}
                  placeholder={t('Reconcile Bank Statement')}
                />
              </FormField>
              <FormField label={t('Description')} required span={2} hint={t('When should the agent use this skill? One sentence.')}>
                <Input
                  value={draft.description}
                  onChange={(event) => setDraft({ ...draft, description: event.target.value })}
                  placeholder={t('Use when the user asks to reconcile a bank statement.')}
                />
              </FormField>
            </FormGrid>
          </LariFormSection>

          <LariFormSection title={t('Instructions')}>
            <FormGrid columns={1}>
              <FormField label={t('Instructions')} required hint={t('What the agent should do, step by step.')}>
                <Input.TextArea
                  value={draft.instructions}
                  onChange={(event) => setDraft({ ...draft, instructions: event.target.value })}
                  spellCheck={false}
                  rows={10}
                />
              </FormField>
            </FormGrid>
          </LariFormSection>

          <LariFormSection title={t('Access and labels')}>
            <FormGrid columns={2}>
              <FormField label={t('Allowed tools')} span={2} hint={t('Granted once the agent reads this skill.')}>
                <MultiSelect
                  aria-label={t('Allowed tools')}
                  placeholder={t('Select allowed tools')}
                  searchPlaceholder={t('Search tools')}
                  options={allowedToolOptions}
                  value={allowedToolValues}
                  onChange={(allowedTools) => setDraft({ ...draft, allowedTools })}
                />
              </FormField>
              <FormField label={t('Owner module')} hint={t('The part of the system this skill belongs to. Leave “skills” if unsure.')}>
                <Input
                  value={draft.ownerModule}
                  onChange={(event) => setDraft({ ...draft, ownerModule: event.target.value })}
                />
              </FormField>
              <FormField label={t('Tags')}>
                <MultiSelect
                  aria-label={t('Skill tags')}
                  placeholder={t('Select or add tags')}
                  searchPlaceholder={t('Search or add a tag')}
                  allowCustomValues
                  options={skillTagOptions}
                  value={draft.tags}
                  onChange={(tags) => setDraft({ ...draft, tags })}
                />
              </FormField>
            </FormGrid>
            <LariSettingToggle
              title={t('Enabled')}
              description={t('A disabled skill stays in the catalog but agents cannot find or load it.')}
              checked={draft.isEnabled}
              onChange={(isEnabled) => setDraft({ ...draft, isEnabled })}
            />
          </LariFormSection>
        </Modal>
      )}
    </>
  );
}





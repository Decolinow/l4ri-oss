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
  LariAlert,
  LariEmptyState as EmptyState,
  LariFormSection,
  LariLoading as LoadingState,
  LariModal as Modal,
  LariMultiSelect as MultiSelect,
  LariSettingToggle,
  LariStatusTag,
} from '../../design-system/components';
import { AdminSkill, AdminTool, SkillImportResult } from '../../types';
import { Button, Input, Tag, Tooltip, Upload as AntUpload } from 'antd';
import {
  DownloadOutlined as Download, EditOutlined, LoadingOutlined as Loader2, SaveOutlined as Save, DeleteOutlined as Trash2, UploadOutlined as Upload } from '@ant-design/icons';

/** The tools a skill row names before the rest collapse into a "+N" chip. */
const VISIBLE_TOOL_CHIPS = 3;
const BUILT_IN_HINT = 'Built-in: shared with every tenant, so it cannot be edited or deleted here.';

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
      onNotice(`Skill "${saved.key}" saved.`);
    } catch (error) {
      onError(error instanceof Error ? error.message : 'Failed to save skill.');
    } finally {
      setIsSaving(false);
    }
  };

  const remove = async (skill: AdminSkill) => {
    if (!(await confirm(`Delete the skill "${skill.key}"? Agents bound to it will lose access to its tools.`))) return;
    setIsSaving(true);
    try {
      const response = await apiFetch(`/api/admin/skills/${encodeURIComponent(skill.key)}`, { method: 'DELETE' });
      if (!response.ok) throw new Error('Could not delete the skill.');
      await load();
      setEditing(null);
      closeEditor();
      onNotice('Skill deleted.');
    } catch (error) {
      onError(error instanceof Error ? error.message : 'Failed to delete skill.');
    } finally {
      setIsSaving(false);
    }
  };

  const exportSkill = async (skill: AdminSkill) => {
    try {
      const response = await apiFetch(`/api/admin/skills/${encodeURIComponent(skill.key)}/export`);
      if (!response.ok) throw new Error('Could not export the skill.');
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
      onError(error instanceof Error ? error.message : 'Failed to export the skill.');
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
      if (!response.ok) throw new Error('Could not import the selected files.');
      setImportResults(results);
      const succeeded = results.filter((result) => result.success).length;
      await load();
      onNotice(`Imported ${succeeded} of ${results.length} skill file(s).`);
    } catch (error) {
      onError(error instanceof Error ? error.message : 'Failed to import skills.');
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

  /** The granted tools as neutral chips with their display names (the id is in the tooltip); the rest collapse into "+N". */
  const renderToolChips = (names: string[]) => {
    if (names.length === 0) return '—';
    const label = (name: string) => tools.find((tool) => tool.name === name)?.displayName || name;
    const visible = names.slice(0, VISIBLE_TOOL_CHIPS);
    const hidden = names.slice(VISIBLE_TOOL_CHIPS);
    return (
      <span className="catalog-chips" aria-label={`${names.length} ${names.length === 1 ? 'tool' : 'tools'} granted`}>
        {visible.map((name) => <Tooltip key={name} title={name}><Tag>{label(name)}</Tag></Tooltip>)}
        {hidden.length > 0 ? <Tooltip title={hidden.map(label).join(', ')}><Tag>{`+${hidden.length}`}</Tag></Tooltip> : null}
      </span>
    );
  };

  if (isLoading) {
    return <LoadingState className="integration-loading" label="Loading skills" />;
  }

  if (loadFailure.failure) {
    return <AdminLoadFailure error={loadFailure.failure.error} subject="Skills" onRetry={loadFailure.retry} />;
  }

  return (
    <>
      <div className="integration-shell">
        {importResults && (
          <LariAlert
            tone={importResults.every((result) => result.success) ? 'success' : 'warning'}
            heading="Import result"
            onDismiss={() => setImportResults(null)}
          >
            <ul className="catalog-import-results">
              {importResults.map((result) => (
                <li key={result.fileName}>
                  {result.fileName}: {result.success ? `imported as "${result.key}"` : result.error}
                </li>
              ))}
            </ul>
          </LariAlert>
        )}
        <EntityTable
          newLabel="New skill"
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
                icon={isImporting ? <Loader2  className="spin lari-u-font-size-16px" /> : <Upload className="lari-u-font-size-16px" />}
                disabled={isImporting}
              >
                Import SKILL.md
              </Button>
            </AntUpload>
          )}
          items={skills}
          getKey={(skill) => skill.key}
          onSelect={(skill) => {
            if (!skill.isShared) beginEdit(skill);
          }}
          getRowLabel={(skill) => skill.key}
          rowActions={(skill) => [
            {
              key: 'edit',
              label: 'Edit',
              icon: <EditOutlined />,
              primary: true,
              disabled: skill.isShared,
              disabledReason: 'Built-in skills are shared and cannot be edited.',
              onClick: () => beginEdit(skill),
            },
            { key: 'export', label: 'Export as SKILL.md', icon: <Download className="lari-u-font-size-16px" />, onClick: () => void exportSkill(skill) },
            {
              key: 'delete',
              label: 'Delete',
              icon: <Trash2 className="lari-u-font-size-14px" />,
              danger: true,
              disabled: skill.isShared,
              disabledReason: 'Built-in skills are shared and cannot be deleted.',
              onClick: () => void remove(skill),
            },
          ]}
          searchPlaceholder="Search skills…"
          getSearchText={(skill) => `${skill.key} ${skill.displayName} ${skill.description}`}
          emptyState={(
            <EmptyState action={{ label: 'New skill', onClick: () => beginEdit() }}>
              No skills yet. Create one or import a <code>SKILL.md</code> file.
            </EmptyState>
          )}
          columns={[
            {
              header: 'Skill',
              render: (skill) => (
                <div className="entity-table__title">
                  <div>
                    <span className="catalog-title-row">
                      <strong>{skill.displayName || skill.key}</strong>
                      {skill.isShared ? <Tooltip title={BUILT_IN_HINT}><Tag>Built-in</Tag></Tooltip> : null}
                    </span>
                    <div><small>{skill.key}</small></div>
                  </div>
                </div>
              ),
            },
            { header: 'Description', kind: 'text', minWidth: 220, render: (skill) => skill.description || '—' },
            {
              header: 'Tools granted',
              render: (skill) => renderToolChips(skill.allowedTools),
            },
            {
              header: 'Status',
              kind: 'status',
              render: (skill) => <LariStatusTag status={skill.isEnabled ? 'Enabled' : 'Disabled'} />,
            },
            { header: 'Version', kind: 'status', render: (skill) => `v${skill.version}` },
          ]}
        />
      </div>

      {showEditor && (
        <Modal
          title={editing ? editing.key : 'New skill'}
          subtitle="Agents find a skill by searching the catalog and load it when it fits; loading a skill grants its listed tools for the rest of the run."
          onClose={closeEditor}
          footer={(
            <FormFooter onCancel={closeEditor}
              blockedReason={describeMissingFields([
                !draft.key.trim() && 'Key',
                !draft.description.trim() && 'Description',
                !draft.instructions.trim() && 'Instructions',
              ])}
              danger={editing ? (
                <Button type="text" danger icon={<Trash2 className="lari-u-font-size-14px" />} onClick={() => remove(editing)} aria-label="Delete skill" title="Delete skill">Delete</Button>
              ) : undefined}
              start={<><small>
                  {editing ? `Version ${editing.version}` : 'The skill becomes available to bound agents after saving.'}
                </small></>}
            >
              <Button
                type="primary"
                icon={isSaving ? <Loader2  className="spin lari-u-font-size-16px" /> : <Save className="lari-u-font-size-16px" />}
                onClick={save}
                disabled={isSaving || !draft.key.trim() || !draft.description.trim() || !draft.instructions.trim()}
              >
                Save skill
              </Button>
            </FormFooter>
          )}
        >
          <LariFormSection title="Basics">
            <FormGrid columns={2}>
              <FormField label="Key" required hint={isCreating ? 'Fixed once created.' : undefined}>
                <Input
                  value={draft.key}
                  disabled={!isCreating}
                  onChange={(event) => setDraft({ ...draft, key: event.target.value })}
                  placeholder="finance.reconcile-bank-statement"
                />
              </FormField>
              <FormField label="Display name">
                <Input
                  value={draft.displayName}
                  onChange={(event) => setDraft({ ...draft, displayName: event.target.value })}
                  placeholder="Reconcile Bank Statement"
                />
              </FormField>
              <FormField label="Description" required span={2} hint="Shown to the model as a trigger condition. Keep it to one sentence.">
                <Input
                  value={draft.description}
                  onChange={(event) => setDraft({ ...draft, description: event.target.value })}
                  placeholder="Use when the user asks to reconcile a bank statement."
                />
              </FormField>
            </FormGrid>
          </LariFormSection>

          <LariFormSection title="Instructions">
            <FormGrid columns={1}>
              <FormField label="Instructions" required hint="The full body, loaded only when the agent reads this skill.">
                <Input.TextArea
                  value={draft.instructions}
                  onChange={(event) => setDraft({ ...draft, instructions: event.target.value })}
                  spellCheck={false}
                  rows={10}
                />
              </FormField>
            </FormGrid>
          </LariFormSection>

          <LariFormSection title="Access and labels">
            <FormGrid columns={2}>
              <FormField label="Allowed tools" span={2} hint="Granted once the agent reads this skill.">
                <MultiSelect
                  aria-label="Allowed tools"
                  placeholder="Select allowed tools"
                  searchPlaceholder="Search tools"
                  options={allowedToolOptions}
                  value={allowedToolValues}
                  onChange={(allowedTools) => setDraft({ ...draft, allowedTools })}
                />
              </FormField>
              <FormField label="Owner module">
                <Input
                  value={draft.ownerModule}
                  onChange={(event) => setDraft({ ...draft, ownerModule: event.target.value })}
                />
              </FormField>
              <FormField label="Tags">
                <MultiSelect
                  aria-label="Skill tags"
                  placeholder="Select or add tags"
                  searchPlaceholder="Search or add a tag"
                  allowCustomValues
                  options={skillTagOptions}
                  value={draft.tags}
                  onChange={(tags) => setDraft({ ...draft, tags })}
                />
              </FormField>
            </FormGrid>
            <LariSettingToggle
              title="Enabled"
              description="A disabled skill stays in the catalog but agents cannot find or load it."
              checked={draft.isEnabled}
              onChange={(isEnabled) => setDraft({ ...draft, isEnabled })}
            />
          </LariFormSection>
        </Modal>
      )}
    </>
  );
}





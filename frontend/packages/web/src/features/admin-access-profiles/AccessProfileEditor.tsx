import React, { useMemo, useState } from 'react';
import { Button, Typography } from 'antd';
import { ArrowRightOutlined, SaveOutlined } from '@ant-design/icons';
import { useAuth } from '../../app/AuthContext';
import {
  LariFormField as FormField,
  LariFormFooter as FormFooter,
  LariFormGrid as FormGrid,
  LariFormInput as FormInput,
  LariFormTextarea as FormTextarea,
  describeMissingFields,
} from '../../design-system/components/LariForm';
import { LariAlert } from '../../design-system/components/LariAlert';
import { LariModal } from '../../design-system/components/LariModal';
import { lariIcons } from '../../design-system/icons/lariIcons';
import type { AccessProfile, PermissionCatalogue } from '../../types';
import { AccessApiError, describeAccessError, isAccessApiError, useAccessProfilesApi } from './accessProfilesApi';
import { AccessProfileUsagePanel } from './AccessProfileUsagePanel';
import { PermissionChecklist } from './PermissionChecklist';
import { useAccessProfileUsage } from './useAccessProfileUsage';
import { catalogueLabel, diffPermissions, indexCatalogue, isStrongerThanCaller } from './accessCatalog';
import './accessProfiles.css';

const NAME_MAX = 60;
const NAME_MIN = 2;
const DESCRIPTION_MAX = 280;
const DESCRIPTION_MAX_LINES = 4;

const AccessProfileIcon = lariIcons.accessProfile;

type Step = 'form' | 'review';

export interface AccessProfileEditorProps {
  /** The saved profile to edit or view; null creates a new one. */
  profile: AccessProfile | null;
  catalogue: PermissionCatalogue;
  /** Every profile of the tenant, to tell which permissions the signed-in person keeps through their other profiles. */
  profiles: readonly AccessProfile[];
  /** The permissions a clone left out because the caller does not hold them. Shown once, at the top. */
  droppedPermissions?: readonly string[];
  onClose: () => void;
  /** Called with the saved profile; `created` is true for a new one. The list is reloaded by the caller (the answer has no user count). */
  onSaved: (profile: AccessProfile, created: boolean) => void;
  /** Offered in the footer of a read-only profile. */
  onClone: (profile: AccessProfile) => void;
  onNavigate?: (path: string) => void;
}

interface FieldErrors {
  name?: string;
  description?: string;
}

function lineCount(text: string): number {
  return text.length === 0 ? 0 : text.split(/\r\n|\r|\n/).length;
}

/**
 * The editor of one access profile, in a wide modal (full screen on a phone): name and description with counters, the
 * grouped permission checklist, the "Used by" panel and, when editing, a review step that lists what was added and removed
 * before anything is saved. A built-in profile, and one that grants more than the caller holds, open read-only with Clone.
 */
export function AccessProfileEditor({
  profile,
  catalogue,
  profiles,
  droppedPermissions = [],
  onClose,
  onSaved,
  onClone,
  onNavigate,
}: AccessProfileEditorProps) {
  const api = useAccessProfilesApi();
  const { profile: session } = useAuth();
  const index = useMemo(() => indexCatalogue(catalogue), [catalogue]);
  const labelFor = (id: string) => catalogueLabel(index, id);

  const isNew = profile === null;
  const readOnlyReason = profile?.builtIn
    ? 'Built-in profiles are defined in code and cannot be changed. Clone it to make a custom profile.'
    : profile && isStrongerThanCaller(index, profile.permissions)
      ? 'You cannot change this profile because it grants permissions you do not hold. Clone it to get a copy with the ones you hold.'
      : null;
  const readOnly = readOnlyReason !== null;

  // `base` is the saved version the draft is compared with; a reload after a conflict replaces it and keeps the draft.
  const [base, setBase] = useState<AccessProfile | null>(profile);
  const [name, setName] = useState(profile?.name ?? '');
  const [description, setDescription] = useState(profile?.description ?? '');
  const [permissions, setPermissions] = useState<string[]>(() => [...(profile?.permissions ?? [])]);
  const [step, setStep] = useState<Step>('form');
  const [isSaving, setIsSaving] = useState(false);
  const [fieldErrors, setFieldErrors] = useState<FieldErrors>({});
  const [formError, setFormError] = useState<string | null>(null);
  const [conflict, setConflict] = useState<AccessProfile | null>(null);
  const [reloadedFrom, setReloadedFrom] = useState<AccessProfile | null>(null);

  const usage = useAccessProfileUsage(profile?.id ?? null);

  const trimmedName = name.trim();
  const changes = diffPermissions(base?.permissions ?? [], permissions);
  const nameChanged = base ? trimmedName !== base.name : false;
  const descriptionChanged = base ? description.trim() !== (base.description ?? '').trim() : false;
  const hasChanges = base === null
    ? true
    : changes.added.length > 0 || changes.removed.length > 0 || nameChanged || descriptionChanged;
  const nameInvalid = trimmedName.length < NAME_MIN;
  const descriptionTooLong = lineCount(description) > DESCRIPTION_MAX_LINES;

  // Permissions the signed-in person would lose: removed here and not granted by another profile they hold.
  const ownLoss = useMemo(() => {
    if (!base || !session?.profileIds?.includes(base.id)) return [];
    const others = new Set<string>();
    for (const other of profiles) {
      if (other.id !== base.id && session.profileIds?.includes(other.id)) other.permissions.forEach((id) => others.add(id.toLowerCase()));
    }
    return changes.removed.filter((id) => !others.has(id.toLowerCase()));
  }, [base, changes.removed, profiles, session?.profileIds]);

  const missing = describeMissingFields([nameInvalid && `Name (${NAME_MIN} to ${NAME_MAX} characters)`]);

  const fail = (error: unknown) => {
    if (isAccessApiError(error, 'version_conflict')) {
      setConflict(error.current ?? base);
      setStep('form');
      setFormError(null);
      return;
    }
    if (error instanceof AccessApiError && (error.code === 'name_taken' || error.code === 'invalid_name' || error.code === 'reserved_name')) {
      setFieldErrors({ name: error.code === 'name_taken' ? `An access profile named “${trimmedName}” already exists.` : error.message });
      setStep('form');
      return;
    }
    if (error instanceof AccessApiError && error.code === 'invalid_description') {
      setFieldErrors({ description: error.message });
      setStep('form');
      return;
    }
    setFormError(describeAccessError(error, labelFor));
    setStep('form');
  };

  const save = async () => {
    setIsSaving(true);
    setFormError(null);
    setFieldErrors({});
    try {
      const input = { name: trimmedName, description: description.trim(), permissions };
      const saved = base === null ? await api.create(input) : await api.update(base.id, input, base.version);
      onSaved(saved, base === null);
    } catch (error) {
      fail(error);
    } finally {
      setIsSaving(false);
    }
  };

  const reloadFromConflict = () => {
    if (!conflict) return;
    setReloadedFrom(base);
    setBase(conflict);
    setConflict(null);
  };

  const discardMine = () => {
    if (!base) return;
    setName(base.name);
    setDescription(base.description ?? '');
    setPermissions([...base.permissions]);
    setReloadedFrom(null);
  };

  const theirs = reloadedFrom && base ? diffPermissions(reloadedFrom.permissions, base.permissions) : null;

  const title = isNew ? 'New access profile' : readOnly ? 'Access profile' : 'Edit access profile';

  const footer = (() => {
    if (readOnly && profile) {
      return (
        <FormFooter onCancel={onClose} cancelLabel="Close">
          <Button type="primary" icon={<lariIcons.clone />} onClick={() => onClone(profile)}>Clone as custom profile</Button>
        </FormFooter>
      );
    }
    if (step === 'review') {
      return (
        <FormFooter onCancel={() => setStep('form')} cancelLabel="Back" cancelDisabled={isSaving}>
          <Button type="primary" icon={<SaveOutlined />} loading={isSaving} onClick={save}>Save changes</Button>
        </FormFooter>
      );
    }
    if (isNew) {
      return (
        <FormFooter onCancel={onClose} blockedReason={missing}>
          <Button type="primary" icon={<SaveOutlined />} loading={isSaving} disabled={nameInvalid || descriptionTooLong} onClick={save}>
            Create profile
          </Button>
        </FormFooter>
      );
    }
    return (
      <FormFooter
        onCancel={onClose}
        blockedReason={missing ?? (descriptionTooLong ? `The description can have ${DESCRIPTION_MAX_LINES} lines at most.` : hasChanges ? undefined : 'No changes to review.')}
      >
        <Button
          type="primary"
          icon={<ArrowRightOutlined />}
          disabled={!hasChanges || nameInvalid || descriptionTooLong}
          onClick={() => setStep('review')}
        >
          Review changes
        </Button>
      </FormFooter>
    );
  })();

  const holders = usage.usage?.userCount;

  return (
    <LariModal
      wide
      className="lari-access-editor-modal"
      title={title}
      icon={<AccessProfileIcon />}
      subtitle={readOnlyReason ?? undefined}
      onClose={onClose}
      footer={footer}
      error={formError ?? undefined}
    >
      {droppedPermissions.length > 0 ? (
        <LariAlert tone="info" heading="Copied with fewer permissions.">
          {`You do not hold ${droppedPermissions.map(labelFor).join(', ')}, so ${droppedPermissions.length === 1 ? 'it was' : 'they were'} left out of the copy.`}
        </LariAlert>
      ) : null}

      {conflict ? (
        <LariAlert tone="warning" heading="Someone else changed this profile." action={{ label: 'Reload', onClick: reloadFromConflict }}>
          Reload to see their version. Your unsaved selection stays here for comparison.
        </LariAlert>
      ) : null}

      {theirs && base ? (
        <LariAlert
          tone="info"
          heading={`Showing the latest version (${base.version}).`}
          action={{ label: 'Discard my changes', onClick: discardMine }}
        >
          {[
            theirs.added.length > 0 ? `They added ${theirs.added.map(labelFor).join(', ')}.` : '',
            theirs.removed.length > 0 ? `They removed ${theirs.removed.map(labelFor).join(', ')}.` : '',
            reloadedFrom && reloadedFrom.name !== base.name ? `They renamed it to “${base.name}”.` : '',
            'Your selection is unchanged. Saving applies it on top.',
          ].filter(Boolean).join(' ')}
        </LariAlert>
      ) : null}

      {step === 'review' && base ? (
        <section className="lari-access-diff" aria-label="Review changes">
          <Typography.Title level={5} className="lari-access-diff__title">Review changes</Typography.Title>
          {nameChanged ? <p className="lari-access-diff__line">{`Renamed from “${base.name}” to “${trimmedName}”.`}</p> : null}
          {descriptionChanged ? <p className="lari-access-diff__line">The description changed.</p> : null}
          <DiffList kind="added" ids={changes.added} labelFor={labelFor} />
          <DiffList kind="removed" ids={changes.removed} labelFor={labelFor} />
          {changes.added.length === 0 && changes.removed.length === 0 ? (
            <p className="lari-access-diff__line">The permissions are the same.</p>
          ) : null}
          <p className="lari-access-diff__line lari-access-diff__applies">
            {holders === undefined
              ? 'Applies to everyone who holds this profile on their next request.'
              : `Applies to ${holders} ${holders === 1 ? 'user' : 'users'} on their next request.`}
          </p>
          {ownLoss.length > 0 ? (
            <LariAlert tone="warning" heading="This takes access from you.">
              {`You hold this profile and no other profile of yours grants ${ownLoss.map(labelFor).join(', ')}. You would lose ${ownLoss.length === 1 ? 'it' : 'them'} on your next request.`}
            </LariAlert>
          ) : null}
        </section>
      ) : (
        <div className="lari-access-editor">
          <FormGrid columns={1}>
            <FormField
              label="Name"
              required
              error={fieldErrors.name}
              hint={readOnly ? undefined : `${NAME_MIN} to ${NAME_MAX} characters. It is unique in this tenant.`}
            >
              <FormInput
                value={name}
                maxLength={NAME_MAX}
                showCount
                disabled={readOnly}
                autoComplete="off"
                onChange={(event) => { setName(event.target.value); setFieldErrors((current) => ({ ...current, name: undefined })); }}
              />
            </FormField>
            <FormField
              label="Description"
              error={fieldErrors.description}
              hint={readOnly ? undefined : `Optional. Up to ${DESCRIPTION_MAX} characters and ${DESCRIPTION_MAX_LINES} lines.`}
            >
              <FormTextarea
                value={description}
                maxLength={DESCRIPTION_MAX}
                showCount
                rows={3}
                disabled={readOnly}
                onChange={(event) => { setDescription(event.target.value); setFieldErrors((current) => ({ ...current, description: undefined })); }}
              />
            </FormField>
          </FormGrid>

          <div className="lari-access-editor__permissions">
            <Typography.Title level={5} className="lari-access-editor__heading">Permissions</Typography.Title>
            <PermissionChecklist catalogue={catalogue} value={permissions} onChange={setPermissions} readOnly={readOnly} />
          </div>

          {profile ? (
            <AccessProfileUsagePanel usage={usage.usage} status={usage.status} onRetry={usage.reload} onNavigate={onNavigate} />
          ) : null}
        </div>
      )}
    </LariModal>
  );
}

function DiffList({ kind, ids, labelFor }: { kind: 'added' | 'removed'; ids: string[]; labelFor: (id: string) => string }) {
  if (ids.length === 0) return null;
  const heading = kind === 'added' ? 'Added' : 'Removed';
  const symbol = kind === 'added' ? '+' : '−';
  return (
    <div className="lari-access-diff__group">
      <Typography.Text strong>{`${heading} (${ids.length})`}</Typography.Text>
      <ul className="lari-access-diff__list">
        {ids.map((id) => (
          <li key={id} className={`lari-access-diff__item lari-access-diff__item--${kind}`}>
            <span className="lari-access-diff__symbol" aria-hidden="true">{symbol}</span>
            <span className="sr-only">{`${heading}: `}</span>
            {labelFor(id)}
          </li>
        ))}
      </ul>
    </div>
  );
}

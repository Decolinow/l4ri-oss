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
import { LariSectionTitle } from '../../design-system/components/LariSectionTitle';
import { t, tn } from '../../i18n';

const NAME_MAX = 60;
const NAME_MIN = 2;
const DESCRIPTION_MAX = 280;
const DESCRIPTION_MAX_LINES = 4;

const AccessProfileIcon = lariIcons.accessProfile;

type Step = 'form' | 'review';

export interface AccessProfileEditorProps {
  /** The saved profile to edit or view; null creates a new one. */
  profile: AccessProfile | null;
  /** The person may read profiles and change none: no clone and no list of holders. */
  viewOnly?: boolean;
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
  viewOnly = false,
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
  const readOnlyReason = viewOnly
    ? t('You can read this profile. Changing it needs the permission to manage users and access profiles.')
    : profile?.builtIn
    ? t('Built-in profiles are defined in code and cannot be changed. Clone it to make a custom profile.')
    : profile && isStrongerThanCaller(index, profile.permissions)
      ? t('You cannot change this profile because it grants permissions you do not hold. Clone it to get a copy with the ones you hold.')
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

  const usage = useAccessProfileUsage(viewOnly ? null : profile?.id ?? null);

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

  const missing = describeMissingFields([nameInvalid && t('Name ({min} to {max} characters)', { min: NAME_MIN, max: NAME_MAX })]);

  const fail = (error: unknown) => {
    if (isAccessApiError(error, 'version_conflict')) {
      setConflict(error.current ?? base);
      setStep('form');
      setFormError(null);
      return;
    }
    if (error instanceof AccessApiError && (error.code === 'name_taken' || error.code === 'invalid_name' || error.code === 'reserved_name')) {
      setFieldErrors({ name: error.code === 'name_taken' ? t('An access profile named “{name}” already exists.', { name: trimmedName }) : error.message });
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

  const title = isNew ? t('New access profile') : readOnly ? t('Access profile') : t('Edit access profile');

  const footer = (() => {
    if (readOnly && profile) {
      return (
        <FormFooter onCancel={onClose} cancelLabel={t('Close')}>
          {viewOnly ? null : <Button type="primary" icon={<lariIcons.clone aria-hidden />} onClick={() => onClone(profile)}>{t('Clone as custom profile')}</Button>}
        </FormFooter>
      );
    }
    if (step === 'review') {
      return (
        <FormFooter onCancel={() => setStep('form')} cancelLabel={t('Back')} cancelDisabled={isSaving}>
          <Button type="primary" icon={<SaveOutlined aria-hidden />} loading={isSaving} onClick={save}>{t('Save changes')}</Button>
        </FormFooter>
      );
    }
    if (isNew) {
      return (
        <FormFooter onCancel={onClose} blockedReason={missing}>
          <Button type="primary" icon={<SaveOutlined aria-hidden />} loading={isSaving} disabled={nameInvalid || descriptionTooLong} onClick={save}>
            {t('Create profile')}
          </Button>
        </FormFooter>
      );
    }
    return (
      <FormFooter
        onCancel={onClose}
        blockedReason={missing ?? (descriptionTooLong ? t('The description can have {count} lines at most.', { count: DESCRIPTION_MAX_LINES }) : hasChanges ? undefined : t('No changes to review.'))}
      >
        <Button
          type="primary"
          icon={<ArrowRightOutlined aria-hidden />}
          disabled={!hasChanges || nameInvalid || descriptionTooLong}
          onClick={() => setStep('review')}
        >
          {t('Review changes')}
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
      icon={<AccessProfileIcon aria-hidden />}
      subtitle={readOnlyReason ?? undefined}
      onClose={onClose}
      footer={footer}
      error={formError ?? undefined}
    >
      {droppedPermissions.length > 0 ? (
        <LariAlert tone="info" heading={t('Copied with fewer permissions.')}>
          {tn(droppedPermissions.length, 'You do not hold {names}, so it was left out of the copy.', 'You do not hold {names}, so they were left out of the copy.', { names: droppedPermissions.map(labelFor).join(', ') })}
        </LariAlert>
      ) : null}

      {conflict ? (
        <LariAlert tone="warning" heading={t('Someone else changed this profile.')} action={{ label: t('Reload'), onClick: reloadFromConflict }}>
          {t('Reload to see their version. Your unsaved selection stays here for comparison.')}
        </LariAlert>
      ) : null}

      {theirs && base ? (
        <LariAlert
          tone="info"
          heading={t('Showing the latest version ({version}).', { version: base.version })}
          action={{ label: t('Discard my changes'), onClick: discardMine }}
        >
          {[
            theirs.added.length > 0 ? t('They added {names}.', { names: theirs.added.map(labelFor).join(', ') }) : '',
            theirs.removed.length > 0 ? t('They removed {names}.', { names: theirs.removed.map(labelFor).join(', ') }) : '',
            reloadedFrom && reloadedFrom.name !== base.name ? t('They renamed it to “{name}”.', { name: base.name }) : '',
            t('Your selection is unchanged. Saving applies it on top.'),
          ].filter(Boolean).join(' ')}
        </LariAlert>
      ) : null}

      {step === 'review' && base ? (
        <section className="lari-access-diff" aria-label={t('Review changes')}>
          <LariSectionTitle className="lari-access-diff__title">{t('Review changes')}</LariSectionTitle>
          {nameChanged ? <p className="lari-access-diff__line">{t('Renamed from “{from}” to “{to}”.', { from: base.name, to: trimmedName })}</p> : null}
          {descriptionChanged ? <p className="lari-access-diff__line">{t('The description changed.')}</p> : null}
          <DiffList kind="added" ids={changes.added} labelFor={labelFor} />
          <DiffList kind="removed" ids={changes.removed} labelFor={labelFor} />
          {changes.added.length === 0 && changes.removed.length === 0 ? (
            <p className="lari-access-diff__line">{t('The permissions are the same.')}</p>
          ) : null}
          <p className="lari-access-diff__line lari-access-diff__applies">
            {holders === undefined
              ? t('Applies to everyone who holds this profile on their next request.')
              : tn(holders, 'Applies to {count} user on their next request.', 'Applies to {count} users on their next request.')}
          </p>
          {ownLoss.length > 0 ? (
            <LariAlert tone="warning" heading={t('This takes access from you.')}>
              {tn(ownLoss.length, 'You hold this profile and no other profile of yours grants {names}. You would lose it on your next request.', 'You hold this profile and no other profile of yours grants {names}. You would lose them on your next request.', { names: ownLoss.map(labelFor).join(', ') })}
            </LariAlert>
          ) : null}
        </section>
      ) : (
        <div className="lari-access-editor">
          <FormGrid columns={1}>
            <FormField
              label={t('Name')}
              required
              error={fieldErrors.name}
              hint={readOnly ? undefined : t('{min} to {max} characters. It is unique in this organization.', { min: NAME_MIN, max: NAME_MAX })}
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
              label={t('Description')}
              error={fieldErrors.description}
              hint={readOnly ? undefined : t('Optional. Up to {max} characters and {lines} lines.', { max: DESCRIPTION_MAX, lines: DESCRIPTION_MAX_LINES })}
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
            <LariSectionTitle className="lari-access-editor__heading">{t('Permissions')}</LariSectionTitle>
            <PermissionChecklist catalogue={catalogue} value={permissions} onChange={setPermissions} readOnly={readOnly} />
          </div>

          {profile && !viewOnly ? (
            <AccessProfileUsagePanel usage={usage.usage} status={usage.status} onRetry={usage.reload} onNavigate={onNavigate} />
          ) : null}
        </div>
      )}
    </LariModal>
  );
}

function DiffList({ kind, ids, labelFor }: { kind: 'added' | 'removed'; ids: string[]; labelFor: (id: string) => string }) {
  if (ids.length === 0) return null;
  const heading = kind === 'added' ? t('Added') : t('Removed');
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

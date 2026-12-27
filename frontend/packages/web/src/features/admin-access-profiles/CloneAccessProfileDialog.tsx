import React, { useState } from 'react';
import { Button } from 'antd';
import {
  LariFormField as FormField,
  LariFormFooter as FormFooter,
  LariFormInput as FormInput,
  describeMissingFields,
} from '../../design-system/components/LariForm';
import { LariModal } from '../../design-system/components/LariModal';
import { lariIcons } from '../../design-system/icons/lariIcons';
import type { AccessProfile, ClonedAccessProfile } from '../../types';
import { AccessApiError, describeAccessError, useAccessProfilesApi } from './accessProfilesApi';
import './accessProfiles.css';
import { t } from '../../i18n';

const NAME_MAX = 60;
const CloneIcon = lariIcons.clone;

/** "Copy of Viewer", cut to the 60 characters a name can have. */
export function defaultCloneName(source: string): string {
  return t('Copy of {name}', { name: source }).slice(0, NAME_MAX);
}

/**
 * Asks for the name of a copy and creates it through the clone route (not through create: the server copies only the
 * permissions the caller holds and answers the ones it left out, `droppedPermissions`).
 */
export function CloneAccessProfileDialog({
  source,
  onClose,
  onCloned,
}: {
  source: AccessProfile;
  onClose: () => void;
  onCloned: (profile: ClonedAccessProfile) => void;
}) {
  const api = useAccessProfilesApi();
  const [name, setName] = useState(() => defaultCloneName(source.name));
  const [nameError, setNameError] = useState<string | null>(null);
  const [formError, setFormError] = useState<string | null>(null);
  const [isSaving, setIsSaving] = useState(false);
  const trimmed = name.trim();

  const clone = async () => {
    setIsSaving(true);
    setFormError(null);
    setNameError(null);
    try {
      onCloned(await api.clone(source.id, trimmed));
    } catch (error) {
      if (error instanceof AccessApiError && ['name_taken', 'invalid_name', 'reserved_name'].includes(error.code ?? '')) {
        setNameError(error.code === 'name_taken' ? t('An access profile named “{name}” already exists.', { name: trimmed }) : error.message);
      } else {
        setFormError(describeAccessError(error));
      }
    } finally {
      setIsSaving(false);
    }
  };

  return (
    <LariModal
      title={t('Clone access profile')}
      icon={<CloneIcon aria-hidden />}
      subtitle={t('The copy starts with the permissions of “{name}” that you hold.', { name: source.name })}
      onClose={onClose}
      error={formError ?? undefined}
      footer={(
        <FormFooter onCancel={onClose} cancelDisabled={isSaving} blockedReason={describeMissingFields([trimmed.length < 2 && t('Name (2 to 60 characters)')])}>
          <Button type="primary" icon={<CloneIcon aria-hidden />} loading={isSaving} disabled={trimmed.length < 2} onClick={clone}>
            {t('Clone profile')}
          </Button>
        </FormFooter>
      )}
    >
      <FormField label={t('Name of the copy')} required error={nameError ?? undefined} hint={t('2 to 60 characters. It is unique in this organization.')}>
        <FormInput
          value={name}
          maxLength={NAME_MAX}
          showCount
          autoFocus
          autoComplete="off"
          onChange={(event) => { setName(event.target.value); setNameError(null); }}
        />
      </FormField>
    </LariModal>
  );
}

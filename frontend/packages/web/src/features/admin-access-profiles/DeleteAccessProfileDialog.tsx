import React, { useState } from 'react';
import { Button, Typography } from 'antd';
import { DeleteOutlined } from '@ant-design/icons';
import { LariAlert } from '../../design-system/components/LariAlert';
import { LariFormFooter as FormFooter } from '../../design-system/components/LariForm';
import { LariModal } from '../../design-system/components/LariModal';
import type { AccessProfile } from '../../types';
import { describeAccessError, isAccessApiError, useAccessProfilesApi } from './accessProfilesApi';
import { AccessProfileUsagePanel, isInUse } from './AccessProfileUsagePanel';
import { useAccessProfileUsage } from './useAccessProfileUsage';
import './accessProfiles.css';
import { t } from '../../i18n';

/**
 * The confirmation of a delete. It loads what references the profile first: while a user, an agent or the registration
 * defaults still use it, the dialog lists them, disables Delete and says what to do (the API refuses the same with
 * `409 profile_in_use`).
 */
export function DeleteAccessProfileDialog({
  profile,
  onClose,
  onDeleted,
  onNavigate,
}: {
  profile: AccessProfile;
  onClose: () => void;
  onDeleted: (profile: AccessProfile) => void;
  onNavigate?: (path: string) => void;
}) {
  const api = useAccessProfilesApi();
  const { usage, status, reload } = useAccessProfileUsage(profile.id);
  const [isDeleting, setIsDeleting] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const blocked = usage !== null && isInUse(usage);
  const onlyDefault = usage !== null && usage.userCount === 0 && usage.agentCount === 0 && usage.registrationDefault;

  const remove = async () => {
    setIsDeleting(true);
    setError(null);
    try {
      await api.remove(profile.id);
      onDeleted(profile);
    } catch (failure) {
      if (isAccessApiError(failure, 'profile_in_use')) reload();
      setError(describeAccessError(failure));
    } finally {
      setIsDeleting(false);
    }
  };

  return (
    <LariModal
      title={t('Delete access profile?')}
      icon={<DeleteOutlined aria-hidden />}
      onClose={onClose}
      error={error ?? undefined}
      footer={(
        <FormFooter onCancel={onClose} cancelDisabled={isDeleting}>
          <Button danger type="primary" icon={<DeleteOutlined aria-hidden />} loading={isDeleting} disabled={status !== 'ready' || blocked} onClick={remove}>
            {t('Delete profile')}
          </Button>
        </FormFooter>
      )}
    >
      {blocked ? (
        <LariAlert tone="warning" heading={t('“{name}” is in use.', { name: profile.name })}>
          {onlyDefault ? t('Remove it from the registration defaults first.') : t('Remove the profile from these users and agents first.')}
        </LariAlert>
      ) : (
        <Typography.Paragraph>{t('Delete “{name}”? This cannot be undone.', { name: profile.name })}</Typography.Paragraph>
      )}
      <AccessProfileUsagePanel usage={usage} status={status} onRetry={reload} onNavigate={onNavigate} />
    </LariModal>
  );
}

import React, { useState } from 'react';
import { Button, Input } from 'antd';
import { LariModal } from '../../../design-system/components/LariModal';
import {
  LariFormField,
  LariFormFooter,
  LariFormToggleField,
  describeMissingFields,
} from '../../../design-system/components/LariForm';
import { t } from '../../../i18n';

export interface NewPhone {
  name: string;
  number: string;
  bsuid: string | null;
  onlyBsuid: boolean;
}

export function NewPhoneDialog({
  suggestion,
  busy,
  error,
  onCreate,
  onClose,
}: {
  suggestion: string;
  busy: boolean;
  error: string | null;
  onCreate: (phone: NewPhone) => void;
  onClose: () => void;
}) {
  const [name, setName] = useState('');
  const [number, setNumber] = useState(suggestion);
  const [bsuid, setBsuid] = useState('');
  const [onlyBsuid, setOnlyBsuid] = useState(false);
  const missing = describeMissingFields([
    !name.trim() && t('Name'),
    onlyBsuid && !bsuid.trim() && t('User id at Meta (BSUID)'),
  ]);

  return (
    <LariModal
      title={t('New test phone')}
      onClose={onClose}
      error={error}
      footer={(
        <LariFormFooter>
          <Button onClick={onClose}>{t('Cancel')}</Button>
          <Button
            type="primary"
            loading={busy}
            disabled={Boolean(missing)}
            title={missing}
            onClick={() => onCreate({ name: name.trim(), number, bsuid: bsuid.trim() || null, onlyBsuid })}
          >
            {t('Create phone')}
          </Button>
        </LariFormFooter>
      )}
    >
      <LariFormField label={t('Name')} required>
        <Input value={name} onChange={(event) => setName(event.target.value)} />
      </LariFormField>
      <LariFormField
        label={t('Test number (+55 00, does not exist)')}
        hint={t('Note it down: to authorize this phone, use the same number. Later it only appears masked.')}
      >
        <Input inputMode="numeric" value={number} onChange={(event) => setNumber(event.target.value)} />
      </LariFormField>
      <LariFormField label={t('User id at Meta (BSUID)')}>
        <Input value={bsuid} onChange={(event) => setBsuid(event.target.value)} />
      </LariFormField>
      <LariFormToggleField
        label={t('Send without the phone number')}
        optionLabel={t('Only the user id')}
        control="switch"
        checked={onlyBsuid}
        onChange={setOnlyBsuid}
      />
    </LariModal>
  );
}

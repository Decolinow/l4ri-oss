import React, { useEffect, useState } from 'react';
import { t } from '../../i18n';
import { useApiRequest } from '../../hooks/useApiRequest';
import {
  LariAdminCard,
  LariFormField as FormField,
  LariFormSelect as FormSelect,
  LariFormToggleField,
} from '../../design-system/components';
import { RagSourceAccess } from '../../types';

/**
 * The tenant switch that allows downloading source documents. It is left out when the server does not offer the setting.
 */
export function RagSourceSettingsCard({
  onNotice,
  onError,
}: {
  onNotice: (message: string) => void;
  onError: (message: string | null) => void;
}) {
  const requestJson = useApiRequest();
  const [allowed, setAllowed] = useState<boolean | null>(null);
  const [isSaving, setIsSaving] = useState(false);

  useEffect(() => {
    let active = true;
    const load = async () => {
      try {
        const data = await requestJson('/api/admin/rag/source-settings') as { allowSourceDownload?: unknown } | null;
        if (active && typeof data?.allowSourceDownload === 'boolean') setAllowed(data.allowSourceDownload);
      } catch {
        // A server without the setting has nothing to switch.
      }
    };
    void load();
    return () => { active = false; };
  }, [requestJson]);

  if (allowed === null) return null;

  const change = async (next: boolean) => {
    setIsSaving(true);
    onError(null);
    try {
      await requestJson('/api/admin/rag/source-settings', {
        method: 'PUT',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ allowSourceDownload: next }),
      });
      setAllowed(next);
      onNotice(next ? t('Source documents can now be downloaded.') : t('Source documents can no longer be downloaded.'));
    } catch (error) {
      onError(error instanceof Error ? error.message : t('Failed to save the download setting.'));
    } finally {
      setIsSaving(false);
    }
  };

  return (
    <LariAdminCard
      className="rag-source-settings"
      title={t('Applies to every collection')}
      description={t('Source downloads. A document marked as reference only is never downloadable.')}
    >
      <LariFormToggleField
        label={t('Source documents')}
        optionLabel={t('Allow downloading source documents')}
        control="switch"
        hint={t('People who can use a collection can download the files behind the sources an answer cites.')}
        checked={allowed}
        disabled={isSaving}
        onChange={(next) => { void change(next); }}
      />
    </LariAdminCard>
  );
}

/** Whether one document (or one batch being added) follows the tenant setting or is only used as reference. */
export function RagSourceAccessField({
  value,
  onChange,
  hint,
  disabled,
}: {
  value: RagSourceAccess;
  onChange: (value: RagSourceAccess) => void;
  hint?: string;
  disabled?: boolean;
}) {
  return (
    <FormField label={t('Source download')} hint={hint}>
      <FormSelect
        aria-label={t('Source download')}
        value={value}
        disabled={disabled}
        onChange={(event) => onChange(event.target.value as RagSourceAccess)}
      >
        <option value="FollowTenant">{t('Follow the organization setting')}</option>
        <option value="ReferenceOnly">{t('Reference only (never downloadable)')}</option>
      </FormSelect>
    </FormField>
  );
}

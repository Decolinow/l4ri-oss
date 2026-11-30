import React, { useCallback, useEffect, useState } from 'react';
import {
  LariFormField as FormField,
  LariFormGrid as FormGrid,
  LariFormFooter as FormFooter,
  describeMissingFields,
} from '../../design-system/components/LariForm';
import { useApiRequest } from '../../hooks/useApiRequest';
import { AdminLoadFailure, useLoadFailure } from '../admin/loadFailure';
import { useLariConfirm } from '../../design-system/hooks';
import { LariDataTable as EntityTable } from '../../design-system/components/LariDataTable';
import { LariAlert } from '../../design-system/components/LariAlert';
import { LariModal as Modal } from '../../design-system/components/LariModal';
import { LariLoading as LoadingState } from '../../design-system/components/LariLoading';
import { Button, Input, Typography } from 'antd';
import { LariEmptyState } from '../../design-system/components/LariEmptyState';
import { lariIcons } from '../../design-system/icons/lariIcons';
import { LoadingOutlined as Loader2, SaveOutlined as Save } from '@ant-design/icons';

const Key = lariIcons.secret;

export default function SecretsAdminPanel({
  onNotice,
  onError,
}: {
  onNotice: (message: string) => void;
  onError: (message: string | null) => void;
}) {
  const [keys, setKeys] = useState<string[]>([]);
  const [isCreating, setIsCreating] = useState(false);
  const [isReplacing, setIsReplacing] = useState(false);
  const [newKey, setNewKey] = useState('');
  const [newValue, setNewValue] = useState('');
  const [isLoading, setIsLoading] = useState(true);
  const [isSaving, setIsSaving] = useState(false);

  const requestJson = useApiRequest();
  const loadFailure = useLoadFailure();
  const { confirm } = useLariConfirm();

  const load = useCallback(async () => {
    const data = await requestJson('/api/admin/secrets');
    setKeys(data);
  }, [requestJson]);

  useEffect(() => {
    setIsLoading(true);
    load()
      .catch(loadFailure.fail)
      .finally(() => setIsLoading(false));
  }, [load, onError, loadFailure.attempt]);

  const save = async () => {
    if (!newKey.trim() || !newValue.trim()) {
      onError('Key and value are required.');
      return;
    }

    setIsSaving(true);
    onError(null);
    try {
      await requestJson('/api/admin/secrets', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({
          key: newKey.trim(),
          value: newValue.trim(),
        }),
      });
      onNotice('Secret saved successfully.');
      setNewKey('');
      setNewValue('');
      setIsCreating(false);
      await load();
    } catch (error) {
      onError(error instanceof Error ? error.message : 'Failed to save secret.');
    } finally {
      setIsSaving(false);
    }
  };

  const remove = async (key: string) => {
    if (!(await confirm(`Permanently delete the secret "${key}"?`))) return;

    try {
      await requestJson(`/api/admin/secrets/${encodeURIComponent(key)}`, {
        method: 'DELETE',
      });
      onNotice('Secret removed.');
      await load();
    } catch (error) {
      onError(error instanceof Error ? error.message : 'Failed to remove.');
    }
  };

  if (isLoading) {
    return (
      <div className="admin-grid">
        <LoadingState className="admin-loading-inline" label="Loading secrets..." />
      </div>
    );
  }

  if (loadFailure.failure) {
    return <AdminLoadFailure error={loadFailure.failure.error} subject="Secrets" onRetry={loadFailure.retry} />;
  }

  return (
    <>
      <Typography.Paragraph type="secondary" className="secrets-intro">
        Secret values are stored encrypted and are never shown again: a secret can only be replaced or removed.
      </Typography.Paragraph>
      <EntityTable
        newLabel="New secret"
        onNew={() => {
          setNewKey('');
          setNewValue('');
          setIsReplacing(false);
          setIsCreating(true);
        }}
        items={keys}
        getKey={(key) => key}
        onEdit={(key) => {
          // A stored value is never readable, so "edit" means replacing the value of this key.
          setNewKey(key);
          setNewValue('');
          setIsReplacing(true);
          setIsCreating(true);
        }}
        onDelete={(key) => remove(key)}
        getRowLabel={(key) => key}
        searchPlaceholder="Search secrets…"
        getSearchText={(key) => key}
        emptyState={<LariEmptyState>No secrets registered.</LariEmptyState>}
        columns={[
          {
            header: 'Key',
            render: (key) => (
              <div className="entity-table__title">
                <span className="entity-card__icon"><Key className="lari-u-font-size-16px" /></span>
                <code className="secret-key">{key}</code>
              </div>
            ),
          },
        ]}
      />

      {isCreating && (
        <Modal
          title={isReplacing ? 'Replace secret value' : 'New secret'}
          subtitle={isReplacing
            ? 'Enter the new value for this key. It replaces the stored value and is never shown again.'
            : 'The value will be encrypted with AES-256 and never shown again.'}
          icon={<Key className="lari-u-font-size-18px" />}
          onClose={() => !isSaving && setIsCreating(false)}
          footer={(
            <FormFooter
              onCancel={() => setIsCreating(false)}
              blockedReason={describeMissingFields([!newKey && 'Key', !newValue && 'Secret value'])}
            >
              <Button
                type="primary"
                icon={isSaving ? <Loader2 className="spin lari-u-font-size-16px"  /> : <Save className="lari-u-font-size-16px" />}
                onClick={save}
                disabled={isSaving || !newKey || !newValue}
              >
                Save secret
              </Button>
            </FormFooter>
          )}
        >
          <FormGrid columns={2}>
            <FormField label="Key" span={2} required hint="The name agents and tools use to refer to this secret.">
              <Input
                type="text"
                placeholder="E.g.: GOOGLE_API_KEY"
                value={newKey}
                onChange={(e) => setNewKey(e.target.value)}
                disabled={isSaving || isReplacing}
                autoFocus={!isReplacing}
              />
            </FormField>
            <FormField label="Secret value" span={2} required>
              <Input
                type="password"
                autoComplete="new-password"
                placeholder="Paste the secret value here"
                value={newValue}
                onChange={(e) => setNewValue(e.target.value)}
                disabled={isSaving}
                autoFocus={isReplacing}
              />
            </FormField>
          </FormGrid>

          <LariAlert tone="note" className="secret-value-note">
            Once saved, the original value cannot be retrieved through the interface — only replaced or removed.
          </LariAlert>
        </Modal>
      )}
    </>
  );
}





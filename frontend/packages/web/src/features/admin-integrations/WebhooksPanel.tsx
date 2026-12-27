import React, { useCallback, useEffect, useState } from 'react';
import { Button, Input, Typography } from 'antd';
import { LoadingOutlined, SaveOutlined } from '@ant-design/icons';
import {
  LariFormField as FormField,
  LariFormFooter as FormFooter,
  LariFormGrid as FormGrid,
  LariFormToggleField as FormToggleField,
  describeMissingFields,
} from '../../design-system/components/LariForm';
import { LariDataTable as EntityTable } from '../../design-system/components/LariDataTable';
import { LariEmptyState } from '../../design-system/components/LariEmptyState';
import { LariAlert } from '../../design-system/components/LariAlert';
import { LariModal as Modal } from '../../design-system/components/LariModal';
import { LariStatusTag } from '../../design-system/components/LariStatusTag';
import { LariCopyChip } from '../../design-system/components/LariCopyChip';
import type { LariRowAction } from '../../design-system/components/LariRowActions';
import { useLariConfirm } from '../../design-system/hooks';
import { useApiRequest } from '../../hooks/useApiRequest';
import { formatDate } from '../../utils/formatting';
import { AdminLoadFailure, useLoadFailure } from '../admin/loadFailure';
import { LariPageSkeleton } from '../../design-system/components/LariPageSkeleton';
import { t } from '../../i18n';
import { useTestRows } from '../admin/useTestRows';

/** A webhook subscription as the API lists it: never the signing secret, only its last four characters. */
export interface Webhook {
  id: string;
  url: string;
  eventTypes: string[];
  enabled: boolean;
  description: string | null;
  secretHint: string;
  createdAt: string;
  createdBy: string;
  updatedAt: string;
}

/** One entry of the delivery log. */
export interface WebhookDelivery {
  id: string;
  subscriptionId: string;
  eventId: string;
  eventType: string;
  status: 'Pending' | 'Succeeded' | 'Failed' | string;
  createdAt: string;
  attemptCount: number;
  lastStatusCode: number | null;
  lastError: string | null;
}

/** The event types the runtime publishes, offered as the default of a new webhook. */
export const DEFAULT_WEBHOOK_EVENTS = 'run.completed, run.failed, approval.requested';

/** Splits the text of the event field (commas, spaces or lines) into a list without empty or repeated entries. */
export function parseEventTypes(text: string): string[] {
  return [...new Set(text.split(/[\s,]+/).map((entry) => entry.trim()).filter(Boolean))];
}

const DELIVERY_LIMIT = 50;

/**
 * The outbound webhooks of the tenant: the subscriptions (create, edit, enable, rotate the secret, send a test, delete) and the
 * delivery log with a manual resend. A signing secret is shown once, when it is created or rotated, and is never listed again.
 */
export function WebhooksPanel({
  onNotice,
  onError,
}: {
  onNotice: (message: string) => void;
  onError: (message: string | null) => void;
}) {
  const [webhooks, setWebhooks] = useState<Webhook[]>([]);
  const [deliveries, setDeliveries] = useState<WebhookDelivery[]>([]);
  const [isLoading, setIsLoading] = useState(true);
  const [isSaving, setIsSaving] = useState(false);
  const [editing, setEditing] = useState<Webhook | 'new' | null>(null);
  const [url, setUrl] = useState('');
  const [events, setEvents] = useState(DEFAULT_WEBHOOK_EVENTS);
  const [description, setDescription] = useState('');
  const [enabled, setEnabled] = useState(true);
  const [revealedSecret, setRevealedSecret] = useState<{ url: string; secret: string } | null>(null);

  const requestJson = useApiRequest();
  const loadFailure = useLoadFailure();
  const { confirm } = useLariConfirm();

  const load = useCallback(async () => {
    const [subscriptions, log] = await Promise.all([
      requestJson('/api/admin/webhooks'),
      requestJson(`/api/admin/webhooks/deliveries?limit=${DELIVERY_LIMIT}`),
    ]);
    setWebhooks(Array.isArray(subscriptions) ? subscriptions : []);
    setDeliveries(Array.isArray(log) ? log : []);
  }, [requestJson]);

  useEffect(() => {
    setIsLoading(true);
    load()
      .catch(loadFailure.fail)
      .finally(() => setIsLoading(false));
  }, [load, loadFailure.attempt]);

  const begin = (webhook?: Webhook) => {
    setUrl(webhook?.url ?? '');
    setEvents(webhook ? webhook.eventTypes.join(', ') : DEFAULT_WEBHOOK_EVENTS);
    setDescription(webhook?.description ?? '');
    setEnabled(webhook?.enabled ?? true);
    setEditing(webhook ?? 'new');
  };

  const eventTypes = parseEventTypes(events);

  const save = async () => {
    if (!editing) return;
    setIsSaving(true);
    onError(null);
    try {
      if (editing === 'new') {
        const created = await requestJson('/api/admin/webhooks', {
          method: 'POST',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify({ url: url.trim(), eventTypes, description: description.trim() || null }),
        }) as { webhook: Webhook; secret: string };
        setRevealedSecret({ url: created.webhook.url, secret: created.secret });
        onNotice(t('Webhook created.'));
      } else {
        await requestJson(`/api/admin/webhooks/${editing.id}`, {
          method: 'PATCH',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify({ url: url.trim(), eventTypes, enabled, description: description.trim() }),
        });
        onNotice(t('Webhook saved.'));
      }
      setEditing(null);
      await load();
    } catch (error) {
      onError(error instanceof Error ? error.message : t('Failed to save the webhook.'));
    } finally {
      setIsSaving(false);
    }
  };

  const remove = async (webhook: Webhook) => {
    if (!(await confirm(t('Delete the webhook for {url}? Its delivery log is removed with it.', { url: webhook.url })))) return;
    try {
      await requestJson(`/api/admin/webhooks/${webhook.id}`, { method: 'DELETE' });
      onNotice(t('Webhook deleted.'));
      await load();
    } catch (error) {
      onError(error instanceof Error ? error.message : t('Failed to delete the webhook.'));
    }
  };

  const rotate = async (webhook: Webhook) => {
    try {
      const rotated = await requestJson(`/api/admin/webhooks/${webhook.id}/rotate-secret`, { method: 'POST' }) as { webhook: Webhook; secret: string };
      setRevealedSecret({ url: webhook.url, secret: rotated.secret });
      await load();
    } catch (error) {
      onError(error instanceof Error ? error.message : t('Failed to rotate the secret.'));
    }
  };

  const sendTest = async (webhook: Webhook) => {
    try {
      await requestJson(`/api/admin/webhooks/${webhook.id}/test`, { method: 'POST' });
      onNotice(t('A test event was queued.'));
      await load();
    } catch (error) {
      onError(error instanceof Error ? error.message : t('Failed to queue the test event.'));
    }
  };

  const resend = async (delivery: WebhookDelivery) => {
    try {
      await requestJson(`/api/admin/webhooks/deliveries/${delivery.id}/resend`, { method: 'POST' });
      onNotice(t('The event was queued again.'));
      await load();
    } catch (error) {
      onError(error instanceof Error ? error.message : t('Failed to resend the event.'));
    }
  };

  const webhookActions = (webhook: Webhook): LariRowAction[] => [
    { key: 'test', label: t('Send test'), onClick: () => sendTest(webhook) },
    {
      key: 'rotate',
      label: t('Rotate secret'),
      onClick: () => rotate(webhook),
      confirm: {
        title: t('Rotate the secret of {url}?', { url: webhook.url }),
        description: t('The current secret stops working at once; the new one is shown once.'),
        okText: t('Rotate secret'),
      },
    },
  ];

  const webhookRows = useTestRows(webhooks, (webhook) => [webhook.description, webhook.url]);
  if (isLoading) {
    return <LariPageSkeleton label={t('Loading webhooks')} rows={6} card />;
  }

  if (loadFailure.failure) {
    return <AdminLoadFailure error={loadFailure.failure.error} subject={t('Webhooks')} onRetry={loadFailure.retry} />;
  }

  const urlByWebhook = new Map(webhooks.map((webhook) => [webhook.id, webhook.url]));
  const blocked = describeMissingFields([!url.trim() && t('Address'), eventTypes.length === 0 && t('Event types')]);

  return (
    <>
      <Typography.Paragraph type="secondary">
        {t('A webhook sends a signed notice to an https address you own when a run completes or fails, or when a tool call waits for approval. The notice carries ids and names only, never message content.')}
      </Typography.Paragraph>

      {webhookRows.testSwitch}
      <EntityTable
        aria-label={t('Webhooks')}
        newLabel={t('New webhook')}
        onNew={() => begin()}
        items={webhookRows.visible}
        getKey={(webhook) => webhook.id}
        onEdit={(webhook) => begin(webhook)}
        onDelete={(webhook) => remove(webhook)}
        rowActions={webhookActions}
        getRowLabel={(webhook) => webhook.url}
        searchPlaceholder={t('Search webhooks…')}
        getSearchText={(webhook) => `${webhook.url} ${webhook.description ?? ''} ${webhook.eventTypes.join(' ')}`}
        emptyState={<LariEmptyState>{t('No webhooks yet. Create one to receive run and approval events.')}</LariEmptyState>}
        columns={[
          {
            header: t('Address'),
            render: (webhook) => (
              <div className="entity-table__title">
                <div>
                  <strong>{webhook.url}</strong>
                  {webhook.description ? <small>{webhook.description}</small> : null}
                </div>
              </div>
            ),
          },
          { header: t('Events'), render: (webhook) => <code>{webhook.eventTypes.join(', ')}</code> },
          {
            header: t('Status'),
            render: (webhook) => <LariStatusTag status={webhook.enabled ? 'enabled' : 'disabled'} tone={webhook.enabled ? 'success' : 'neutral'} />,
          },
          { header: t('Secret'), render: (webhook) => <code>…{webhook.secretHint}</code> },
        ]}
      />

      <Typography.Title level={5}>{t('Recent deliveries')}</Typography.Title>
      <EntityTable
        aria-label={t('Webhook deliveries')}
        canCreate={false}
        items={deliveries}
        getKey={(delivery) => delivery.id}
        rowActions={(delivery) => [{ key: 'resend', label: t('Resend'), onClick: () => resend(delivery) }]}
        getRowLabel={(delivery) => `${delivery.eventType} ${delivery.eventId}`}
        searchPlaceholder={t('Search deliveries…')}
        getSearchText={(delivery) => `${delivery.eventType} ${delivery.eventId} ${delivery.status} ${urlByWebhook.get(delivery.subscriptionId) ?? ''}`}
        emptyState={<LariEmptyState>{t('No deliveries yet.')}</LariEmptyState>}
        columns={[
          { header: t('Event'), render: (delivery) => <code>{delivery.eventType}</code> },
          { header: t('Address'), render: (delivery) => urlByWebhook.get(delivery.subscriptionId) ?? delivery.subscriptionId },
          {
            header: t('Status'),
            render: (delivery) => (
              <LariStatusTag
                status={delivery.status}
                toneMap={{ Succeeded: 'success', Failed: 'error', Pending: 'warning' }}
              />
            ),
          },
          { header: t('Attempts'), render: (delivery) => delivery.attemptCount },
          {
            header: t('Last answer'),
            render: (delivery) => (delivery.lastStatusCode !== null ? String(delivery.lastStatusCode) : delivery.lastError ?? ''),
          },
          { header: t('Queued'), render: (delivery) => formatDate(delivery.createdAt) },
        ]}
      />

      {editing && (
        <Modal
          title={editing === 'new' ? t('New webhook') : t('Edit webhook')}
          subtitle={t('Events are sent as a signed POST. The address must be public https.')}
          onClose={() => !isSaving && setEditing(null)}
          footer={(
            <FormFooter onCancel={() => setEditing(null)} blockedReason={blocked}>
              <Button
                type="primary"
                icon={isSaving ? <LoadingOutlined aria-hidden /> : <SaveOutlined aria-hidden />}
                onClick={save}
                disabled={isSaving || Boolean(blocked)}
              >
                {t('Save webhook')}
              </Button>
            </FormFooter>
          )}
        >
          <FormGrid columns={2}>
            <FormField label={t('Address')} span={2} required>
              <Input
                type="url"
                placeholder="https://hooks.example.com/lari"
                value={url}
                onChange={(event) => setUrl(event.target.value)}
                disabled={isSaving}
                autoFocus
              />
            </FormField>
            <FormField
              label={t('Event types')}
              span={2}
              required
              hint={t('Names such as run.completed, a prefix such as run.*, or * for every event. Separate them with commas.')}
            >
              <Input value={events} onChange={(event) => setEvents(event.target.value)} disabled={isSaving} />
            </FormField>
            <FormField label={t('Description')} span={2}>
              <Input
                maxLength={200}
                value={description}
                onChange={(event) => setDescription(event.target.value)}
                disabled={isSaving}
              />
            </FormField>
            {editing !== 'new' && (
              <FormToggleField label={t('Delivery')} optionLabel={t('Enabled')} checked={enabled} onChange={setEnabled} control="switch" span={2} />
            )}
          </FormGrid>
        </Modal>
      )}

      {revealedSecret && (
        <Modal
          title={t('Signing secret')}
          subtitle={revealedSecret.url}
          onClose={() => setRevealedSecret(null)}
          footer={<Button type="primary" onClick={() => setRevealedSecret(null)}>{t('Done')}</Button>}
        >
          <LariCopyChip value={revealedSecret.secret} label={t('signing secret')} />
          <LariAlert tone="warning">
            {t('Copy the secret now. It is shown only once and cannot be read again; rotate it to get a new one.')}
          </LariAlert>
        </Modal>
      )}
    </>
  );
}

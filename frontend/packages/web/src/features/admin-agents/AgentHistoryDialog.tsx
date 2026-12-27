import { useEffect, useState } from 'react';
import { Button, Flex, Tag, Typography } from 'antd';
import { LariModal } from '../../design-system/components/LariModal';
import { useApiRequest } from '../../hooks/useApiRequest';
import { useLariConfirm } from '../../design-system/hooks';
import { useAdminFormatters } from '../../hooks/useFormatters';
import { useUsdMoney } from '../../hooks/useUsdMoney';
import { formatDisplayCurrency } from '../../utils/formatting';
import { humanize } from '../../utils/labels';
import { t } from '../../i18n';
import { describeUser } from '../../utils/userLabels';
import { useTenantUserOptions } from '../admin/useTenantUserOptions';
import type { AdminAgent } from '../../types';
import { OVERRIDE_FIELD_LABELS } from './agentOverrides';

interface AgentVersion {
  versionId: string;
  savedAt: string;
  savedBy?: string | null;
  isCurrent: boolean;
  changedFields: string[];
  /** The value of each changed field before and after, as JSON. */
  changes?: { field: string; before?: string | null; after?: string | null }[];
}

const fieldName = (field: string) => (field === 'name' ? t('Name') : t(OVERRIDE_FIELD_LABELS[field] ?? humanize(field)));

const LANGUAGE_NAMES: Readonly<Record<string, () => string>> = { 'pt-BR': () => t('Portuguese (Brazil)'), 'en-US': () => t('English') };

/** A stored JSON value as a person reads it. */
function readValue(json: string | null | undefined): string {
  if (!json) return '—';
  let value: unknown;
  try {
    value = JSON.parse(json);
  } catch {
    return json;
  }
  if (value === null || value === '' || (Array.isArray(value) && value.length === 0)) return '—';
  if (typeof value === 'boolean') return value ? t('Yes') : t('No');
  if (Array.isArray(value) && value.every((item) => typeof item !== 'object')) return value.join(', ');
  return typeof value === 'object' ? JSON.stringify(value) : String(value);
}

/** The saved versions of one agent: when, by whom, what changed, and going back to one of them. */
export function AgentHistoryDialog({ agent, onClose, onRestored }: {
  agent: AdminAgent;
  onClose: () => void;
  onRestored: (saved: AdminAgent) => void;
}) {
  const requestJson = useApiRequest();
  const { confirm } = useLariConfirm();
  const { formatDate } = useAdminFormatters();
  const users = useTenantUserOptions();
  const money = useUsdMoney();
  // Costs are kept in dollars and read in the money the editor types them in; a language code reads as its name.
  const changeValue = (field: string, json: string | null | undefined) => {
    const text = readValue(json);
    if (/CostUsd$/i.test(field) && text !== '—' && Number.isFinite(Number(text))) {
      return formatDisplayCurrency(money.shown(Number(text))!, money.symbol === 'R$' ? 'BRL' : 'USD');
    }
    return field === 'replyLanguage' ? LANGUAGE_NAMES[text]?.() ?? text : text;
  };
  const [versions, setVersions] = useState<AgentVersion[] | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [restoring, setRestoring] = useState<string | null>(null);

  useEffect(() => {
    requestJson(`/api/admin/agents/${agent.id}/versions`)
      .then((value) => setVersions(Array.isArray(value) ? (value as AgentVersion[]) : []))
      .catch((failure) => setError(failure instanceof Error ? failure.message : t('Failed to load the history.')));
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [agent.id]);

  const restore = async (version: AgentVersion) => {
    if (!(await confirm(t('The agent goes back to the version saved on {date}. The current one stays in the history.', { date: formatDate(version.savedAt, 'datetime') }), {
      title: t('Restore this version?'),
      confirmLabel: t('Restore'),
    }))) return;
    setRestoring(version.versionId);
    setError(null);
    try {
      onRestored(await requestJson(`/api/admin/agents/${agent.id}/versions/${version.versionId}/restore`, { method: 'POST' }) as AdminAgent);
    } catch (failure) {
      setError(failure instanceof Error ? failure.message : t('Failed to restore the version.'));
      setRestoring(null);
    }
  };

  return (
    <LariModal title={t('History of {name}', { name: agent.name })} onClose={onClose} error={error} wide>
      {versions?.length === 0 && <Typography.Paragraph>{t('No earlier versions.')}</Typography.Paragraph>}
      <ul className="lari-u-list-reset">
        {(versions ?? []).map((version, index) => {
          // The oldest version with nothing changed against an earlier one is the creation of the agent.
          const creation = index === versions!.length - 1 && version.changedFields.length === 0;
          return (
          <li key={version.versionId}>
            <Flex justify="space-between" align="center" gap="small" wrap>
              <div>
                <Typography.Text strong>{formatDate(version.savedAt, 'datetime')}</Typography.Text>
                {version.isCurrent && <Tag>{t('Current')}</Tag>}
                <div>
                  <Typography.Text type="secondary">
                    {[
                      version.savedBy
                        ? t(creation ? 'Created by {user}' : 'Saved by {user}', { user: describeUser(version.savedBy, users).text })
                        : t('Author not recorded'),
                      version.changedFields.map(fieldName).join(', '),
                    ].filter(Boolean).join(' · ')}
                  </Typography.Text>
                </div>
                {version.changes?.map((change) => (
                  <Typography.Paragraph key={change.field} className="lari-u-overflow-wrap-anywhere" ellipsis={{ rows: 2, expandable: true, symbol: t('Show all') }}>
                    {t('{field}: {before} → {after}', { field: fieldName(change.field), before: changeValue(change.field, change.before), after: changeValue(change.field, change.after) })}
                  </Typography.Paragraph>
                ))}
              </div>
              {!version.isCurrent && (
                <Button loading={restoring === version.versionId} onClick={() => void restore(version)}>{t('Restore')}</Button>
              )}
            </Flex>
          </li>
          );
        })}
      </ul>
    </LariModal>
  );
}

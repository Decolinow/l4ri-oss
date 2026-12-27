import { useEffect, useState } from 'react';
import { Button } from 'antd';
import { LariModal } from '../../design-system/components/LariModal';
import { LariFormGrid as FormGrid } from '../../design-system/components/LariForm';
import { useApiRequest } from '../../hooks/useApiRequest';
import { useCanUse } from '../admin/useCanUse';
import { PERMISSIONS } from '../admin/adminPermissions';
import { getLanguage, t } from '../../i18n';
import { useUsdMoney } from '../../hooks/useUsdMoney';
import { formatDisplayCurrency } from '../../utils/formatting';
import { RunLimitField } from './AgentRunLimitsFields';
import { runLimitProblem, type RunLimitKey } from './agentRunSettings';

type Limits = Record<RunLimitKey, number | null>;
const KEYS: RunLimitKey[] = [
  'maxToolCalls', 'maxRunSeconds', 'maxRunCostUsd', 'maxDelegationDepth', 'maxToolSeconds', 'maxParallelToolCalls',
  'maxParallelDelegations', 'maxChildAgents', 'maxActiveSkills', 'modelCallRetries', 'maxSystemPromptLength',
];
const toLimits = (source: Partial<Limits> | undefined): Limits =>
  Object.fromEntries(KEYS.map((key) => [key, source?.[key] ?? null])) as Limits;

/** The run limits of the organization's agents. Changing them needs the permission to configure the system. */
export function AgentRunLimitsDialog({ onClose, onNotice }: { onClose: () => void; onNotice: (message: string) => void }) {
  const requestJson = useApiRequest();
  const canEdit = useCanUse()(PERMISSIONS.systemConfigure);
  const [state, setState] = useState<{ limits: Limits; host: Limits } | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [saving, setSaving] = useState(false);
  const money = useUsdMoney();
  // A limit of the server, written as the field takes it: the cost in the money on screen, any number in the person's language.
  const serverLimit = (key: RunLimitKey, value: number) => (key === 'maxRunCostUsd'
    ? formatDisplayCurrency(money.shown(value)!, money.symbol === 'R$' ? 'BRL' : 'USD')
    : new Intl.NumberFormat(getLanguage()).format(value));

  useEffect(() => {
    requestJson('/api/admin/run-limits')
      .then((value) => {
        const data = value as { limits?: Partial<Limits>; host?: Partial<Limits> };
        setState({ limits: toLimits(data.limits), host: toLimits(data.host) });
      })
      .catch((failure) => setError(failure instanceof Error ? failure.message : t('Failed to load the limits.')));
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);

  const save = async () => {
    if (!state) return;
    setSaving(true);
    setError(null);
    try {
      await requestJson('/api/admin/run-limits', {
        method: 'PUT',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(state.limits),
      });
      onNotice(t('Execution limits saved.'));
      onClose();
    } catch (failure) {
      setError(failure instanceof Error ? failure.message : t('Failed to save the limits.'));
    } finally {
      setSaving(false);
    }
  };

  const invalid = Boolean(state) && KEYS.some((key) => runLimitProblem(key, state!.limits[key]));

  return (
    <LariModal
      title={t('Execution limits')}
      subtitle={canEdit
        ? t('They apply to every agent of your organization. An agent can set a lower value, never a higher one.')
        : t('Changing these needs the permission to configure the system.')}
      onClose={onClose}
      error={error}
      footer={(
        <>
          <Button onClick={onClose}>{t('Cancel')}</Button>
          <Button type="primary" loading={saving} disabled={!canEdit || !state || invalid} onClick={() => void save()}>
            {t('Save')}
          </Button>
        </>
      )}
    >
      {state && (
        <fieldset disabled={!canEdit} className="lari-u-fieldset-reset">
          <FormGrid columns={2}>
            {KEYS.map((key) => (
              <RunLimitField
                key={key}
                name={key}
                value={state.limits[key]}
                onChange={(value) => setState({ ...state, limits: { ...state.limits, [key]: value } })}
                emptyHint={state.host[key] === null
                  ? t('Empty: no limit set by the server.')
                  : t('Empty: the server\'s {limit}.', { limit: serverLimit(key, state.host[key]!) })}
              />
            ))}
          </FormGrid>
        </fieldset>
      )}
    </LariModal>
  );
}

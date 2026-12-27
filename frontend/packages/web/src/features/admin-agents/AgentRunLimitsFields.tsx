import { Button } from 'antd';
import { LariFormField as FormField } from '../../design-system/components/LariForm';
import { LariUsdInput } from '../../design-system/components/LariUsdInput';
import { useUsdMoney } from '../../hooks/useUsdMoney';
import { formatDisplayCurrency } from '../../utils/formatting';
import { t } from '../../i18n';
import { ceilingProblem, RUN_LIMIT_BOUNDS, runLimitProblem, type RunLimitKey } from './agentRunSettings';
import { LariNumberInput } from '../../design-system/components/LariNumberInput';

const LABELS: Record<RunLimitKey, () => string> = {
  maxToolCalls: () => t('Tool call limit'),
  maxRunSeconds: () => t('Time limit of one run (seconds)'),
  maxRunCostUsd: () => t('Cost limit of one run'),
  maxDelegationDepth: () => t('Delegation depth'),
  maxToolSeconds: () => t('Time limit of one tool call (seconds)'),
  maxParallelToolCalls: () => t('Tools running at the same time'),
  maxParallelDelegations: () => t('Delegations running at the same time'),
  maxChildAgents: () => t('Delegated agents in one run'),
  maxActiveSkills: () => t('Active skills in one conversation'),
  modelCallRetries: () => t('Retries of a model call'),
  maxSystemPromptLength: () => t('Largest instruction (characters)'),
};

/** One run limit: a number that may be left empty to inherit. The cost is typed in reais when there is a rate and kept in dollars. */
export function RunLimitField({ name, value, onChange, emptyHint, ceiling }: {
  name: RunLimitKey;
  value: number | null;
  onChange: (value: number | null) => void;
  emptyHint: string;
  /** The organization's limit, shown on the agent screen. */
  ceiling?: number | null;
}) {
  const money = useUsdMoney();
  const label = LABELS[name]();
  const problem = runLimitProblem(name, value);
  const cost = name === 'maxRunCostUsd';
  const [min, max] = RUN_LIMIT_BOUNDS[name];
  const amount = (dollars: number) => formatDisplayCurrency(money.shown(dollars)!, money.symbol === 'R$' ? 'BRL' : 'USD');
  // The bounds are kept in dollars; the message says them in the money the field is typed in.
  const shown = (value: number) => (cost ? amount(value) : value);
  const limited = ceiling !== null && ceiling !== undefined;
  const above = limited && ceilingProblem(value, ceiling)
    ? t('Above your organization\'s limit of {limit}.', { limit: shown(ceiling) })
    : undefined;
  // The organization's limit is the highest an agent may type, so the range of the message stops there too.
  const highest = limited ? Math.min(max, ceiling) : max;
  const error = cost && (problem || above)
    ? t(limited ? 'Use a value from {min} to {max}, your organization\'s limit.' : 'Use a value from {min} to {max}.', { min: shown(min), max: shown(highest) })
    : problem ?? above;
  const hint = limited ? t('Your organization\'s limit: {limit}. Empty uses it.', { limit: shown(ceiling) }) : emptyHint;
  // An empty field still says the value in force.
  const placeholder = limited ? t('{limit} · from your organization', { limit: shown(ceiling) }) : undefined;
  const shared = { 'aria-label': label, className: 'lari-u-width-100-percent', value, onChange, placeholder };
  return (
    <FormField label={label} error={error} hint={hint}>
      {cost ? <LariUsdInput {...shared} step={0.5} /> : <LariNumberInput {...shared} step={1} />}
      {limited && value !== null && (
        <Button type="link" size="small" onClick={() => onChange(null)}>{t('Use the organization\'s')}</Button>
      )}
    </FormField>
  );
}

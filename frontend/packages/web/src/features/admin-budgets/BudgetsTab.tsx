import React, { useState } from 'react';
import {
  LariFormField as FormField,
  LariFormGrid as FormGrid,
  LariFormFooter as FormFooter,
  LariFormToggleField,
  describeMissingFields,
} from '../../design-system/components/LariForm';
import { useAuth } from '../../app/AuthContext';
import { useApiRequest } from '../../hooks/useApiRequest';
import { useAdminFormatters } from '../../hooks/useFormatters';
import { useUsdToBrlRate } from '../../utils/reais';
import { agentDisplayName } from '../../utils/agentName';
import { useLariConfirm } from '../../design-system/hooks';
import { LariDataTable as EntityTable } from '../../design-system/components/LariDataTable';
import { LariCurrencySelect } from '../../design-system/components/LariCurrencySelect';
import {
  LariFormSelect as FormSelect,
  LariModal as Modal,
} from '../../design-system/components';
import { AdminAgent, AdminBudget, UserAccessProfile } from '../../types';
import { Button, Input, Tooltip } from 'antd';
import { LariStatusTag } from '../../design-system/components/LariStatusTag';
import { LariAlert } from '../../design-system/components/LariAlert';
import { LariDecimalInput } from '../../design-system/components/LariDecimalInput';
import type { LariDecimalValidity } from '../../design-system/components/LariDecimalInput';
import { LoadingOutlined as Loader2, SaveOutlined as Save, DeleteOutlined as Trash2 } from '@ant-design/icons';
import { lariIcons } from '../../design-system/icons/lariIcons';
import { budgetAgentLabel, PERIOD_ADJECTIVES } from './budgetLabel';
import { formatBudgetMoney } from './budgetMoney';
import { useUsdMoney } from '../../hooks/useUsdMoney';
import { t } from '../../i18n';
import { ModuleSpendNotices } from '../../app/frontend/ModuleSpendNotices';

/** The "Set a monthly limit" preset: the whole tenant, US$50 a month, alert at 80%. */
export const PRESET_MONTHLY_BUDGET = {
  userId: null,
  agentId: null,
  limitType: 'Currency',
  limit: 50,
  period: 'Monthly',
  alertThreshold: 0.8,
  isActive: true,
  currency: 'USD',
  maxTokensPerConversation: null,
  maxTokensPerEmbedding: null,
  maxTokensTotal: null,
} as const;

type BudgetDraft = Omit<AdminBudget, 'id' | 'tenantId'>;

const emptyBudget: BudgetDraft = {
  userId: '',
  limitType: 'Currency',
  limit: 100,
  period: 'Monthly',
  alertThreshold: 0.8,
  isActive: true,
  currency: 'USD',
  agentId: '',
  maxTokensPerConversation: null,
  maxTokensPerEmbedding: null,
  maxTokensTotal: null,
};

/** The icon of a budget: tokens for a token budget, money for a cost budget (one icon per concept). */
function BudgetIcon({ limitType, className }: { limitType: AdminBudget['limitType']; className?: string }) {
  const Icon = limitType === 'Tokens' ? lariIcons.tokens : lariIcons.money;
  return <Icon aria-hidden className={className} />;
}

/** The dollars behind an amount in reais. What the form field wires on its control (id, hints, errors) goes to the input. */
function DollarsTooltip({ title, children, ...field }: { title?: string; children: React.ReactElement }) {
  return (
    <Tooltip title={title}>
      <span>{React.cloneElement(children, field)}</span>
    </Tooltip>
  );
}

export function BudgetsTab({
  budgets,
  onBudgetsChange,
  users,
  agents,
  onNotice,
  onError,
  listLoading = false,
}: {
  budgets: AdminBudget[];
  onBudgetsChange: (budgets: AdminBudget[]) => void;
  users: UserAccessProfile[];
  agents: AdminAgent[];
  onNotice: (message: string) => void;
  onError: (message: string | null) => void;
  /** The list is still on its way: the table shows placeholder rows instead of saying it is empty. */
  listLoading?: boolean;
}) {
  const { apiFetch } = useAuth();
  const requestJson = useApiRequest();
  const { formatMoney, formatNumber } = useAdminFormatters();
  useUsdToBrlRate();
  const { confirm } = useLariConfirm();
  const [editingBudget, setEditingBudget] = useState<AdminBudget | null>(null);
  const [budgetDraft, setBudgetDraft] = useState<BudgetDraft>(emptyBudget);
  const money = useUsdMoney(budgetDraft.currency);
  const [isSaving, setIsSaving] = useState(false);
  const [showEditor, setShowEditor] = useState(false);
  // The limit text is not a complete number: the draft keeps the last good limit, so saving is blocked until it is fixed.
  const [limitIssue, setLimitIssue] = useState<LariDecimalValidity>({ invalid: false, message: null });

  const beginBudget = (budget?: AdminBudget) => {
    setEditingBudget(budget || null);
    setBudgetDraft(
      budget
        ? {
            userId: budget.userId || '',
            limitType: budget.limitType,
            limit: budget.limit,
            period: budget.period,
            alertThreshold: budget.alertThreshold,
            isActive: budget.isActive,
            currency: budget.currency,
            agentId: budget.agentId || '',
            maxTokensPerConversation: budget.maxTokensPerConversation ?? null,
            maxTokensPerEmbedding: budget.maxTokensPerEmbedding ?? null,
            maxTokensTotal: budget.maxTokensTotal ?? null,
          }
        : emptyBudget
    );
    setLimitIssue({ invalid: false, message: null });
    setShowEditor(true);
  };

  // Only the currency limit is a decimal field; a stale error of it does not block a token budget.
  const limitBlocked = limitIssue.invalid && budgetDraft.limitType === 'Currency';

  const closeEditor = () => setShowEditor(false);

  const saveBudget = async () => {
    if (limitBlocked) return;
    setIsSaving(true);
    onError(null);
    try {
      const saved = await requestJson(
        editingBudget
          ? `/api/admin/budgets/${editingBudget.id}`
          : '/api/admin/budgets',
        {
          method: editingBudget ? 'PUT' : 'POST',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify({
            ...budgetDraft,
            userId: budgetDraft.userId || null,
            agentId: budgetDraft.agentId || null,
            maxTokensPerConversation: budgetDraft.limitType === 'Tokens'
              ? budgetDraft.maxTokensPerConversation ?? null
              : null,
            maxTokensPerEmbedding: budgetDraft.limitType === 'Tokens'
              ? budgetDraft.maxTokensPerEmbedding ?? null
              : null,
            maxTokensTotal: budgetDraft.limitType === 'Tokens'
              ? budgetDraft.maxTokensTotal ?? null
              : null,
            currency: budgetDraft.limitType === 'Currency'
              ? budgetDraft.currency
              : 'TOKENS',
          }),
        }
      );
      const exists = budgets.some((budget) => budget.id === saved.id);
      onBudgetsChange(
        exists
          ? budgets.map((budget) => budget.id === saved.id ? saved : budget)
          : [...budgets, saved]
      );
      setEditingBudget(saved);
      closeEditor();
      onNotice(t('Budget published and applied to upcoming runs.'));
    } catch (error) {
      onError(error instanceof Error ? error.message : t('Failed to save budget.'));
    } finally {
      setIsSaving(false);
    }
  };

  // "USD 100 monthly budget for the whole tenant" / "5,000 tokens daily budget for jdoe on Support Bot".
  const describeBudget = (budget: AdminBudget) => {
    const owner = users.find((user) => user.userId === budget.userId);
    const limit = budget.limitType === 'Currency'
      ? formatBudgetMoney(budget.limit, budget.currency, formatMoney)
      : t('{count} tokens', { count: formatNumber(budget.limit) });
    const description = t('{limit} {period} budget for {owner}', {
      limit,
      period: t(PERIOD_ADJECTIVES[budget.period]),
      owner: owner ? owner.userName : t('the whole organization'),
    });
    return budget.agentId
      ? t('{budget} on {agent}', { budget: description, agent: budgetAgentLabel(budget.agentId, agents) })
      : description;
  };

  // The safe default for a tenant with no limit at all, shown in the editor first: nothing is saved until the person saves it.
  const openPresetBudget = () => {
    beginBudget();
    setBudgetDraft({ ...emptyBudget, ...PRESET_MONTHLY_BUDGET, userId: '', agentId: '' });
  };

  const deleteBudget = async (budget: AdminBudget) => {
    if (!(await confirm(t('Delete the {budget}? This cannot be undone.', { budget: describeBudget(budget) })))) return;
    setIsSaving(true);
    onError(null);
    try {
      const response = await apiFetch(`/api/admin/budgets/${budget.id}`, {
        method: 'DELETE',
      });
      if (!response.ok) throw new Error(t('Could not delete the budget.'));
      onBudgetsChange(budgets.filter((candidate) => candidate.id !== budget.id));
      setEditingBudget(null);
      closeEditor();
      onNotice(t('Budget deleted.'));
    } catch (error) {
      onError(error instanceof Error ? error.message : t('Failed to delete.'));
    } finally {
      setIsSaving(false);
    }
  };

  return (
    <>
      {!listLoading && budgets.length === 0 && (
        <LariAlert
          tone="warning"
          heading={t('No limit for agent runs.')}
          action={{ label: t('Set a monthly limit'), onClick: openPresetBudget, disabled: isSaving }}
        >
          {t('Chat and agent runs are not stopped by cost or tokens. The form starts at US$50 a month for everyone; you can change it before saving.')}
        </LariAlert>
      )}
      <p className="lari-u-margin-0">{t('This tab applies to the whole company.')}</p>
      <ModuleSpendNotices />
      <EntityTable
        newLabel={t('New budget')}
        loading={listLoading}
        onNew={() => beginBudget()}
        items={budgets}
        getKey={(budget) => budget.id}
        onEdit={(budget) => beginBudget(budget)}
        onDelete={(budget) => deleteBudget(budget)}
        getRowLabel={describeBudget}
        searchPlaceholder={t('Search budgets…')}
        getSearchText={(budget) => {
          const owner = users.find((user) => user.userId === budget.userId);
          return `${owner ? owner.userName : t('organization')} ${budget.agentId ? budgetAgentLabel(budget.agentId, agents) : t('all agents')} ${budget.limitType} ${budget.period}`;
        }}
        // The warning above already says there is no limit; an empty table adds no second message.
        emptyState={<></>}
        columns={[
          {
            header: t('Assistant ceiling'),
            render: (budget) => (
              <div className="entity-table__title">
                <span className="entity-card__icon"><BudgetIcon limitType={budget.limitType} className="lari-u-font-size-16px" /></span>
                <div>
                  <strong>
                    {budget.limitType === 'Currency'
                      ? formatBudgetMoney(budget.limit, budget.currency, formatMoney)
                      : t('{count} tokens', { count: formatNumber(budget.limit) })}
                  </strong>
                  <small>{t(budget.period)}</small>
                  {budget.limitType === 'Tokens' && (
                    <small>
                      {(budget.maxTokensTotal ?? null) != null
                        ? t('{count} total', { count: formatNumber(budget.maxTokensTotal!) })
                        : t('no total limit')}
                      {(budget.maxTokensPerConversation ?? null) != null
                        ? ` · ${t('{count}/conversation', { count: formatNumber(budget.maxTokensPerConversation!) })}`
                        : ''}
                      {(budget.maxTokensPerEmbedding ?? null) != null
                        ? ` · ${t('{count}/embedding', { count: formatNumber(budget.maxTokensPerEmbedding!) })}`
                        : ''}
                    </small>
                  )}
                </div>
              </div>
            ),
          },
          {
            header: t('Scope'),
            render: (budget) => {
              const owner = users.find((user) => user.userId === budget.userId);
              const userLabel = owner ? `@${owner.userName}` : t('Organization');
              const agentLabel = budget.agentId ? ` / ${budgetAgentLabel(budget.agentId, agents)}` : '';
              return `${userLabel}${agentLabel}`;
            },
          },
          {
            header: t('Status'),
            render: (budget) => (
              <LariStatusTag status={budget.isActive ? 'Active' : 'Inactive'} labels={{ Active: t('Active'), Inactive: t('Inactive') }} />
            ),
          },
        ]}
      />

      {showEditor && (
        <Modal
          title={editingBudget ? t('Edit budget') : t('New budget')}
          subtitle={t('When the limit is reached, new runs stop until the next period.')}
          icon={<BudgetIcon limitType={budgetDraft.limitType} className="lari-u-font-size-18px" />}
          onClose={closeEditor}
          footer={(
            <FormFooter
              onCancel={closeEditor}
              blockedReason={limitBlocked ? t('Fix the limit: it is not a number.') : describeMissingFields([
                budgetDraft.limit <= 0 && t('Limit'),
                (budgetDraft.alertThreshold <= 0 || budgetDraft.alertThreshold > 1) && t('Consumption alert (1-100%)'),
                budgetDraft.limitType === 'Tokens'
                  && !budgetDraft.maxTokensPerConversation
                  && !budgetDraft.maxTokensPerEmbedding
                  && !budgetDraft.maxTokensTotal
                  && t('at least one token cap'),
              ])}
              danger={editingBudget ? (
                <Button
                  type="text"
                  danger
                  icon={<Trash2 aria-hidden className="lari-u-font-size-14px" />}
                  onClick={() => deleteBudget(editingBudget)}
                  aria-label={t('Delete budget')}
                  title={t('Delete budget')}
                >
                  {t('Delete')}
                </Button>
              ) : undefined}
            >
              <Button
                type="primary"
                icon={isSaving
                  ? <Loader2 aria-hidden  className="spin lari-u-font-size-16px" />
                  : <Save aria-hidden className="lari-u-font-size-16px" />}
                onClick={saveBudget}
                disabled={
                  isSaving
                  || limitBlocked
                  || budgetDraft.limit <= 0
                  || budgetDraft.alertThreshold <= 0
                  || budgetDraft.alertThreshold > 1
                  || (budgetDraft.limitType === 'Tokens'
                    && !budgetDraft.maxTokensPerConversation
                    && !budgetDraft.maxTokensPerEmbedding
                    && !budgetDraft.maxTokensTotal)
                }
              >
                {t('Save budget')}
              </Button>
            </FormFooter>
)}
        >
        <FormGrid columns={2}>
          <FormField label={t('User scope')} span={2}>
            <FormSelect
              aria-label={t('Budget user scope')}
              value={budgetDraft.userId || ''}
              onChange={(event) => setBudgetDraft({
                ...budgetDraft,
                userId: event.target.value,
              })}
            >
              <option value="">{t('Entire organization')}</option>
              {users.map((user) => (
                <option value={user.userId} key={user.userId}>
                  @{user.userName} · {user.displayName}
                </option>
              ))}
            </FormSelect>
          </FormField>
          <FormField label={t('Agent scope')} span={2}>
            <FormSelect
              aria-label={t('Budget agent scope')}
              value={budgetDraft.agentId || ''}
              onChange={(event) => setBudgetDraft({
                ...budgetDraft,
                agentId: event.target.value,
              })}
            >
              <option value="">{t('All agents')}</option>
              {agents.map((agent) => (
                <option value={agent.id} key={agent.id}>
                  {agentDisplayName(agent.name)}
                </option>
              ))}
            </FormSelect>
          </FormField>
          <FormField label={t('Metric')}>
            <FormSelect
              aria-label={t('Budget metric')}
              value={budgetDraft.limitType}
              onChange={(event) => setBudgetDraft({
                ...budgetDraft,
                limitType: event.target.value as BudgetDraft['limitType'],
                currency: budgetDraft.currency === 'TOKENS' ? 'USD' : budgetDraft.currency,
              })}
            >
              <option value="Currency">{t('Financial cost')}</option>
              <option value="Tokens">{t('Tokens')}</option>
            </FormSelect>
          </FormField>
          <FormField label={t('Period')}>
            <FormSelect
              aria-label={t('Budget period')}
              value={budgetDraft.period}
              onChange={(event) => setBudgetDraft({
                ...budgetDraft,
                period: event.target.value as BudgetDraft['period'],
              })}
            >
              <option value="Daily">{t('Daily')}</option>
              <option value="Weekly">{t('Weekly')}</option>
              <option value="Monthly">{t('Monthly')}</option>
              <option value="Lifetime">{t('Lifetime')}</option>
            </FormSelect>
          </FormField>
          <FormField
            label={t('Limit')}
            required
            hint={budgetDraft.limitType === 'Currency'
              ? t('Maximum spend per period.')
              : t('Maximum tokens per period.')}
            error={budgetDraft.limitType === 'Currency' ? limitIssue.message ?? undefined : undefined}
          >
            {budgetDraft.limitType === 'Currency' ? (
              <DollarsTooltip title={money.dollars(budgetDraft.limit)}>
                                <LariDecimalInput
                  prefix={money.symbol}
                  value={String(money.shown(budgetDraft.limit) ?? 0)}
                  onValueChange={(canonical) => setBudgetDraft({ ...budgetDraft, limit: money.toDollars(Number(canonical || 0)) ?? 0 })}
                  onInvalidChange={setLimitIssue}
                />
              </DollarsTooltip>
            ) : (
              <Input
                type="number"
                min="1"
                step="1"
                value={budgetDraft.limit}
                onChange={(event) => setBudgetDraft({ ...budgetDraft, limit: Number(event.target.value) })}
              />
            )}
          </FormField>
          <FormField label={t('Currency')}>
            <LariCurrencySelect
              aria-label={t('Budget currency')}
              value={budgetDraft.limitType === 'Currency' ? budgetDraft.currency : ''}
              placeholder={budgetDraft.limitType === 'Tokens' ? t('Tokens') : t('Select a currency')}
              disabled={budgetDraft.limitType === 'Tokens'}
              onChange={(currency) => setBudgetDraft({
                ...budgetDraft,
                currency,
              })}
            />
          </FormField>
          <FormField label={t('Consumption alert')} required hint={t('Warn at this share of the limit.')}>
            <Input
              type="number"
              min="1"
              max="100"
              step="1"
              suffix="%"
              value={Math.round(budgetDraft.alertThreshold * 100)}
              onChange={(event) => setBudgetDraft({
                ...budgetDraft,
                alertThreshold: Number(event.target.value) / 100,
              })}
            />
          </FormField>
          <LariFormToggleField
            label={t('Status')}
            optionLabel={t('Budget active')}
            control="switch"
            checked={budgetDraft.isActive}
            hint={t('An inactive budget is not enforced.')}
            onChange={(isActive) => setBudgetDraft({ ...budgetDraft, isActive })}
          />
          {budgetDraft.limitType === 'Tokens' && (
            <>
              <FormField label={t('Max tokens per conversation')}>
                <Input
                  type="number"
                  min="1"
                  step="1"
                  placeholder={t('Unlimited')}
                  value={budgetDraft.maxTokensPerConversation ?? ''}
                  onChange={(event) => setBudgetDraft({
                    ...budgetDraft,
                    maxTokensPerConversation: event.target.value
                      ? Number(event.target.value)
                      : null,
                  })}
                />
              </FormField>
              <FormField label={t('Max tokens per embedding')}>
                <Input
                  type="number"
                  min="1"
                  step="1"
                  placeholder={t('Unlimited')}
                  value={budgetDraft.maxTokensPerEmbedding ?? ''}
                  onChange={(event) => setBudgetDraft({
                    ...budgetDraft,
                    maxTokensPerEmbedding: event.target.value
                      ? Number(event.target.value)
                      : null,
                  })}
                />
              </FormField>
              <FormField label={t('Max total tokens per period')} span={2}>
                <Input
                  type="number"
                  min="1"
                  step="1"
                  placeholder={String(budgetDraft.limit)}
                  value={budgetDraft.maxTokensTotal ?? ''}
                  onChange={(event) => setBudgetDraft({
                    ...budgetDraft,
                    maxTokensTotal: event.target.value
                      ? Number(event.target.value)
                      : null,
                  })}
                />
              </FormField>
            </>
          )}
        </FormGrid>

        <LariAlert tone="note" heading={t('Execution policy')}>
          {t('Organization, user and agent scopes compose: the most restrictive limit prevails. Token budgets can also cap usage per conversation, per embedding or in total.')}
        </LariAlert>

        </Modal>
      )}
    </>
  );
}






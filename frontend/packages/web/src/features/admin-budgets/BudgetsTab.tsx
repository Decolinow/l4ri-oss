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
import { useFormatters } from '../../hooks/useFormatters';
import { useLariConfirm } from '../../design-system/hooks';
import { LariDataTable as EntityTable } from '../../design-system/components/LariDataTable';
import { LariCurrencySelect } from '../../design-system/components/LariCurrencySelect';
import {
  LariEmptyState as EmptyState,
  LariFormSelect as FormSelect,
  LariModal as Modal,
} from '../../design-system/components';
import { AdminAgent, AdminBudget, UserAccessProfile } from '../../types';
import { Button, Input } from 'antd';
import { LariStatusTag } from '../../design-system/components/LariStatusTag';
import { LariAlert } from '../../design-system/components/LariAlert';
import { LariDecimalInput } from '../../design-system/components/LariDecimalInput';
import type { LariDecimalValidity } from '../../design-system/components/LariDecimalInput';
import { LoadingOutlined as Loader2, SaveOutlined as Save, DeleteOutlined as Trash2 } from '@ant-design/icons';
import { lariIcons } from '../../design-system/icons/lariIcons';
import { budgetAgentLabel } from './budgetLabel';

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
  return <Icon className={className} />;
}

export function BudgetsTab({
  budgets,
  onBudgetsChange,
  users,
  agents,
  onNotice,
  onError,
}: {
  budgets: AdminBudget[];
  onBudgetsChange: (budgets: AdminBudget[]) => void;
  users: UserAccessProfile[];
  agents: AdminAgent[];
  onNotice: (message: string) => void;
  onError: (message: string | null) => void;
}) {
  const { apiFetch } = useAuth();
  const requestJson = useApiRequest();
  const { formatMoney, formatNumber } = useFormatters();
  const { confirm } = useLariConfirm();
  const [editingBudget, setEditingBudget] = useState<AdminBudget | null>(null);
  const [budgetDraft, setBudgetDraft] = useState<BudgetDraft>(emptyBudget);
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
      onNotice('Budget published and applied to upcoming runs.');
    } catch (error) {
      onError(error instanceof Error ? error.message : 'Failed to save budget.');
    } finally {
      setIsSaving(false);
    }
  };

  // "USD 100 monthly budget for the whole tenant" / "5,000 tokens daily budget for jdoe on Support Bot".
  const describeBudget = (budget: AdminBudget) => {
    const owner = users.find((user) => user.userId === budget.userId);
    const limit = budget.limitType === 'Currency'
      ? formatMoney(budget.limit, budget.currency)
      : `${formatNumber(budget.limit)} tokens`;
    return `${limit} ${budget.period.toLowerCase()} budget for ${owner ? owner.userName : 'the whole tenant'}${budget.agentId ? ` on ${budgetAgentLabel(budget.agentId, agents)}` : ''}`;
  };

  const deleteBudget = async (budget: AdminBudget) => {
    if (!(await confirm(`Delete the ${describeBudget(budget)}? This cannot be undone.`))) return;
    setIsSaving(true);
    onError(null);
    try {
      const response = await apiFetch(`/api/admin/budgets/${budget.id}`, {
        method: 'DELETE',
      });
      if (!response.ok) throw new Error('Could not delete the budget.');
      onBudgetsChange(budgets.filter((candidate) => candidate.id !== budget.id));
      setEditingBudget(null);
      closeEditor();
      onNotice('Budget deleted.');
    } catch (error) {
      onError(error instanceof Error ? error.message : 'Failed to delete.');
    } finally {
      setIsSaving(false);
    }
  };

  return (
    <>
      <EntityTable
        newLabel="New budget"
        onNew={() => beginBudget()}
        items={budgets}
        getKey={(budget) => budget.id}
        onEdit={(budget) => beginBudget(budget)}
        onDelete={(budget) => deleteBudget(budget)}
        getRowLabel={describeBudget}
        searchPlaceholder="Search budgets…"
        getSearchText={(budget) => {
          const owner = users.find((user) => user.userId === budget.userId);
          return `${owner ? owner.userName : 'tenant'} ${budget.agentId ? budgetAgentLabel(budget.agentId, agents) : 'all agents'} ${budget.limitType} ${budget.period}`;
        }}
        emptyState={(
          <EmptyState>
            No limit configured. Without an active budget, runs have no
            financial or token blocking.
          </EmptyState>
        )}
        columns={[
          {
            header: 'Limit',
            render: (budget) => (
              <div className="entity-table__title">
                <span className="entity-card__icon"><BudgetIcon limitType={budget.limitType} className="lari-u-font-size-16px" /></span>
                <div>
                  <strong>
                    {budget.limitType === 'Currency'
                      ? formatMoney(budget.limit, budget.currency)
                      : `${formatNumber(budget.limit)} tokens`}
                  </strong>
                  <small>{budget.period}</small>
                  {budget.limitType === 'Tokens' && (
                    <small>
                      {(budget.maxTokensTotal ?? null) != null
                        ? `${formatNumber(budget.maxTokensTotal!)} total`
                        : 'no total limit'}
                      {(budget.maxTokensPerConversation ?? null) != null
                        ? ` · ${formatNumber(budget.maxTokensPerConversation!)}/conversation`
                        : ''}
                      {(budget.maxTokensPerEmbedding ?? null) != null
                        ? ` · ${formatNumber(budget.maxTokensPerEmbedding!)}/embedding`
                        : ''}
                    </small>
                  )}
                </div>
              </div>
            ),
          },
          {
            header: 'Scope',
            render: (budget) => {
              const owner = users.find((user) => user.userId === budget.userId);
              const userLabel = owner ? `@${owner.userName}` : 'Tenant';
              const agentLabel = budget.agentId ? ` / ${budgetAgentLabel(budget.agentId, agents)}` : '';
              return `${userLabel}${agentLabel}`;
            },
          },
          {
            header: 'Status',
            render: (budget) => (
              <LariStatusTag status={budget.isActive ? 'Active' : 'Inactive'} />
            ),
          },
        ]}
      />

      {showEditor && (
        <Modal
          title={editingBudget ? 'Edit budget' : 'New budget'}
          subtitle="The runtime checks the limit before starting each new run."
          icon={<BudgetIcon limitType={budgetDraft.limitType} className="lari-u-font-size-18px" />}
          onClose={closeEditor}
          footer={(
            <FormFooter
              onCancel={closeEditor}
              blockedReason={limitBlocked ? 'Fix the limit: it is not a number.' : describeMissingFields([
                budgetDraft.limit <= 0 && 'Limit',
                (budgetDraft.alertThreshold <= 0 || budgetDraft.alertThreshold > 1) && 'Consumption alert (1-100%)',
                budgetDraft.limitType === 'Tokens'
                  && !budgetDraft.maxTokensPerConversation
                  && !budgetDraft.maxTokensPerEmbedding
                  && !budgetDraft.maxTokensTotal
                  && 'at least one token cap',
              ])}
              danger={editingBudget ? (
                <Button
                  type="text"
                  danger
                  icon={<Trash2 className="lari-u-font-size-14px" />}
                  onClick={() => deleteBudget(editingBudget)}
                  aria-label="Delete budget"
                  title="Delete budget"
                >
                  Delete
                </Button>
              ) : undefined}
            >
              <Button
                type="primary"
                icon={isSaving
                  ? <Loader2  className="spin lari-u-font-size-16px" />
                  : <Save className="lari-u-font-size-16px" />}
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
                Save budget
              </Button>
            </FormFooter>
)}
        >
        <FormGrid columns={2}>
          <FormField label="User scope" span={2}>
            <FormSelect
              aria-label="Budget user scope"
              value={budgetDraft.userId || ''}
              onChange={(event) => setBudgetDraft({
                ...budgetDraft,
                userId: event.target.value,
              })}
            >
              <option value="">Entire tenant</option>
              {users.map((user) => (
                <option value={user.userId} key={user.userId}>
                  @{user.userName} · {user.displayName}
                </option>
              ))}
            </FormSelect>
          </FormField>
          <FormField label="Agent scope" span={2}>
            <FormSelect
              aria-label="Budget agent scope"
              value={budgetDraft.agentId || ''}
              onChange={(event) => setBudgetDraft({
                ...budgetDraft,
                agentId: event.target.value,
              })}
            >
              <option value="">All agents</option>
              {agents.map((agent) => (
                <option value={agent.id} key={agent.id}>
                  {agent.name}
                </option>
              ))}
            </FormSelect>
          </FormField>
          <FormField label="Metric">
            <FormSelect
              aria-label="Budget metric"
              value={budgetDraft.limitType}
              onChange={(event) => setBudgetDraft({
                ...budgetDraft,
                limitType: event.target.value as BudgetDraft['limitType'],
                currency: budgetDraft.currency === 'TOKENS' ? 'USD' : budgetDraft.currency,
              })}
            >
              <option value="Currency">Financial cost</option>
              <option value="Tokens">Tokens</option>
            </FormSelect>
          </FormField>
          <FormField label="Period">
            <FormSelect
              aria-label="Budget period"
              value={budgetDraft.period}
              onChange={(event) => setBudgetDraft({
                ...budgetDraft,
                period: event.target.value as BudgetDraft['period'],
              })}
            >
              <option value="Daily">Daily</option>
              <option value="Weekly">Weekly</option>
              <option value="Monthly">Monthly</option>
              <option value="Lifetime">Lifetime</option>
            </FormSelect>
          </FormField>
          <FormField
            label="Limit"
            required
            hint={budgetDraft.limitType === 'Currency' ? 'Maximum spend per period.' : 'Maximum tokens per period.'}
            error={budgetDraft.limitType === 'Currency' ? limitIssue.message ?? undefined : undefined}
          >
            {budgetDraft.limitType === 'Currency' ? (
              <LariDecimalInput
                value={String(budgetDraft.limit)}
                onValueChange={(canonical) => setBudgetDraft({ ...budgetDraft, limit: Number(canonical || 0) })}
                onInvalidChange={setLimitIssue}
              />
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
          <FormField label="Currency">
            <LariCurrencySelect
              aria-label="Budget currency"
              value={budgetDraft.limitType === 'Currency' ? budgetDraft.currency : ''}
              placeholder={budgetDraft.limitType === 'Tokens' ? 'Tokens' : 'Select a currency'}
              disabled={budgetDraft.limitType === 'Tokens'}
              onChange={(currency) => setBudgetDraft({
                ...budgetDraft,
                currency,
              })}
            />
          </FormField>
          <FormField label="Consumption alert" required hint="Warn at this share of the limit.">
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
            label="Status"
            optionLabel="Budget active"
            control="switch"
            checked={budgetDraft.isActive}
            hint="An inactive budget is not enforced."
            onChange={(isActive) => setBudgetDraft({ ...budgetDraft, isActive })}
          />
          {budgetDraft.limitType === 'Tokens' && (
            <>
              <FormField label="Max tokens per conversation">
                <Input
                  type="number"
                  min="1"
                  step="1"
                  placeholder="Unlimited"
                  value={budgetDraft.maxTokensPerConversation ?? ''}
                  onChange={(event) => setBudgetDraft({
                    ...budgetDraft,
                    maxTokensPerConversation: event.target.value
                      ? Number(event.target.value)
                      : null,
                  })}
                />
              </FormField>
              <FormField label="Max tokens per embedding">
                <Input
                  type="number"
                  min="1"
                  step="1"
                  placeholder="Unlimited"
                  value={budgetDraft.maxTokensPerEmbedding ?? ''}
                  onChange={(event) => setBudgetDraft({
                    ...budgetDraft,
                    maxTokensPerEmbedding: event.target.value
                      ? Number(event.target.value)
                      : null,
                  })}
                />
              </FormField>
              <FormField label="Max total tokens per period" span={2}>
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

        <LariAlert tone="note" heading="Execution policy">
          Tenant, user and agent scopes compose: the most restrictive limit prevails.
          Token budgets can also cap usage per conversation, per embedding or in total.
        </LariAlert>

        </Modal>
      )}
    </>
  );
}






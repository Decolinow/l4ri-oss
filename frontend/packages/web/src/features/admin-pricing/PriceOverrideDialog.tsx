import React, { useMemo, useState } from 'react';
import { Button, Input, Select, Space, Typography } from 'antd';
import { DollarOutlined as Coins, LoadingOutlined as Loader2, PlusOutlined, SaveOutlined as Save } from '@ant-design/icons';
import {
  LariFormField as FormField,
  LariFormFooter as FormFooter,
  LariFormGrid as FormGrid,
  LariFormSection,
} from '../../design-system/components/LariForm';
import { LariAlert, LariCopyChip, LariDecimalInput, LariModal as Modal } from '../../design-system/components';
import type { LariDecimalValidity } from '../../design-system/components/LariDecimalInput';
import { LariCurrencySelect } from '../../design-system/components/LariCurrencySelect';
import { useApiRequest } from '../../hooks/useApiRequest';
import { useFormatters } from '../../hooks/useFormatters';
import type { ModuleStatus } from '../../types';
import { ProviderModelFields } from './ProviderModelFields';
import {
  TIER_UNITS,
  buildRequest,
  draftAsView,
  draftFromRow,
  emptyDraft,
  formatPrice,
  isTokenKind,
  kindLabel,
  kindWithArticle,
  mediaPreview,
  overrideAuthor,
  previewCost,
  unitLabel,
  unitsForKind,
  unusableUnits,
  usablePrices,
  type OverrideDraft,
  type PricingRow,
} from './pricingModel';

const PREVIEW_INPUT_TOKENS = 10_000;
const PREVIEW_OUTPUT_TOKENS = 2_000;

/**
 * Sets, changes or adds the host-wide price override of one model: a typed field per price dimension, a required note,
 * a before and after cost preview and the same validation the server applies. With a row it starts from the price in
 * force; without one it adds a price for a model no table lists (provider, model id and kind are chosen).
 */
export function PriceOverrideDialog({
  row,
  kinds,
  unitsByKind,
  modules,
  onClose,
  onSaved,
  onError,
}: {
  /** The model to override; absent when adding a price for a model that is not listed. */
  row?: PricingRow;
  kinds: readonly string[];
  /** The price units each kind can be priced by (`overview.unitsByKind`): the dialog offers only these. */
  unitsByKind?: Readonly<Record<string, readonly string[]>>;
  modules?: ModuleStatus[];
  onClose: () => void;
  onSaved: (message: string) => void;
  onError: (message: string | null) => void;
}) {
  const requestJson = useApiRequest();
  const { locale, formatDate } = useFormatters();
  const [draft, setDraft] = useState<OverrideDraft>(() => (row ? draftFromRow(row, unitsByKind) : emptyDraft()));
  const [isSaving, setIsSaving] = useState(false);
  const [showProblem, setShowProblem] = useState(false);
  // Amounts whose text is not a complete number: the draft keeps the last good value, so saving is blocked until they are fixed.
  const [amountIssues, setAmountIssues] = useState<Record<string, LariDecimalValidity>>({});
  const trackAmount = (key: string) => (validity: LariDecimalValidity) => setAmountIssues((current) => ({ ...current, [key]: validity }));
  const hasAmountIssue = Object.values(amountIssues).some((issue) => issue.invalid);

  const built = useMemo(() => buildRequest(draft, unitsByKind), [draft, unitsByKind]);
  const units = unitsForKind(draft.kind, unitsByKind);
  // Table prices the kind's cost cannot use are not copied into the override: say so instead of dropping them silently.
  const notOverridable = row ? unusableUnits(row.kind, row.effective.prices, unitsByKind) : [];
  const droppedBasis = row
    ? Object.keys(usablePrices(row.kind, row.effective.prices, unitsByKind)).length
      < Object.keys(row.effective.prices).length - notOverridable.length
    : false;
  const tokenUnits = units.filter((info) => info.group === 'tokens');
  const perUnits = units.filter((info) => info.group === 'units');
  const isNew = !row;
  const existing = row?.override ?? null;

  const setPrice = (unit: string, value: string) => setDraft((current) => ({ ...current, prices: { ...current.prices, [unit]: value } }));
  const setTier = (index: number, change: (tier: OverrideDraft['tiers'][number]) => OverrideDraft['tiers'][number]) =>
    setDraft((current) => ({ ...current, tiers: current.tiers.map((tier, position) => (position === index ? change(tier) : tier)) }));

  // Before and after: the price in force now against the draft, for one typical call.
  const before = row ? previewCost(row.effective, PREVIEW_INPUT_TOKENS, PREVIEW_OUTPUT_TOKENS) : null;
  const after = previewCost(draftAsView(draft), PREVIEW_INPUT_TOKENS, PREVIEW_OUTPUT_TOKENS);
  const currency = draft.currency || 'USD';
  // Media kinds: the cost of a typical call of the kind (1 image, 1,000 characters, 10 s of video, ...), same formula as billing.
  const mediaBefore = row && !isTokenKind(draft.kind) ? mediaPreview(draft.kind, row.effective.prices) : null;
  const mediaAfter = isTokenKind(draft.kind) ? null : mediaPreview(draft.kind, draftAsView(draft).prices);

  const save = async () => {
    setShowProblem(true);
    if (!built.body || hasAmountIssue) return;
    setIsSaving(true);
    onError(null);
    try {
      await requestJson(existing ? `/api/admin/pricing/overrides/${existing.id}` : '/api/admin/pricing/overrides', {
        method: existing ? 'PUT' : 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(built.body),
      });
      onSaved(`Price override saved for ${built.body.provider} / ${built.body.modelName}.`);
    } catch (error) {
      onError(error instanceof Error ? error.message : 'Failed to save the price override.');
    } finally {
      setIsSaving(false);
    }
  };

  const priceField = (info: { unit: string; label: string }) => (
    <FormField
      key={info.unit}
      label={info.label}
      required={(info.unit === 'per_1m_input_tokens' && isTokenKind(draft.kind)) || (info.unit === 'per_1m_output_tokens' && draft.kind === 'chat')}
      hint={row?.table?.prices[info.unit] !== undefined ? `Table price: ${formatPrice(row.table.prices[info.unit], row.table.currency, locale)}` : undefined}
      error={amountIssues[info.unit]?.message ?? undefined}
    >
      <LariDecimalInput
        aria-label={info.label}
        value={draft.prices[info.unit] ?? ''}
        placeholder="Not priced"
        disabled={isSaving}
        onValueChange={(canonical) => setPrice(info.unit, canonical)}
        onInvalidChange={trackAmount(info.unit)}
      />
    </FormField>
  );

  return (
    <Modal
      title={isNew ? 'Add price for a model not listed' : `Override price: ${row.provider} / ${row.modelId}`}
      subtitle="The override replaces the table price for every tenant of this host and applies from the next call. Usage recorded with a cost keeps it; embedding usage recorded with an unknown cost is priced when budgets and analytics are computed."
      icon={<Coins className="lari-u-font-size-18px" />}
      onClose={() => !isSaving && onClose()}
      footer={(
        <FormFooter onCancel={onClose} blockedReason={built.problem ?? (hasAmountIssue ? 'Fix the amount that is not a number.' : undefined)}>
          <Button
            type="primary"
            icon={isSaving ? <Loader2 className="spin lari-u-font-size-16px" /> : <Save className="lari-u-font-size-16px" />}
            onClick={save}
            disabled={isSaving || built.body === null || hasAmountIssue}
          >
            Save override
          </Button>
        </FormFooter>
      )}
    >
      <Space orientation="vertical" size="middle" className="lari-u-max-width-100-percent">
        {existing && (
          // One alert, not two: what the override applies to and who set it are one fact about the same override.
          <LariAlert tone="info" className="pricing-alert">
            Applies to {draft.provider} / {draft.modelName}
            {(draft.provider !== row?.provider || draft.modelName !== row?.modelId) && ` (this row, ${row?.provider} / ${row?.modelId}, is priced by that override)`}.
            {' '}Overridden by {overrideAuthor(existing)} on {formatDate(existing.updatedAt)}
            {existing.note ? `: ${existing.note}` : '.'}
          </LariAlert>
        )}
        {row?.effective.source === 'host-config' && (
          <LariAlert tone="info" className="pricing-alert">
            The price in force is set in the host configuration. It cannot be edited here;
            an override on this screen takes precedence over it.
            {row.configKey && <> <LariCopyChip value={row.configKey} label="configuration key" /></>}
          </LariAlert>
        )}
        <FormGrid columns={2}>
          {isNew ? (
            <>
              <ProviderModelFields
                providerModules={modules}
                provider={draft.provider}
                modelName={draft.modelName}
                onChange={(next) => setDraft((current) => ({ ...current, ...next }))}
                disabled={isSaving}
                autoFocus
              />
              <FormField label="Kind" required hint="What the model does: it decides which prices apply.">
                <Select
                  aria-label="Kind"
                  value={draft.kind}
                  disabled={isSaving}
                  options={kinds.map((kind) => ({ value: kind, label: kindLabel(kind) }))}
                  onChange={(kind) => setDraft((current) => ({
                    ...current,
                    kind,
                    // A price typed for a unit the new kind cannot use would never change a cost: drop it with the field.
                    prices: Object.fromEntries(Object.entries(current.prices).filter(([unit]) => unitsForKind(kind, unitsByKind).some((info) => info.unit === unit))),
                    tiers: kind === 'chat' ? current.tiers : [],
                  }))}
                />
              </FormField>
            </>
          ) : (
            <FormField label="Model" span={2}>
              <Typography.Text>{row.displayName} <Typography.Text type="secondary" code>{row.modelId}</Typography.Text> ({kindLabel(row.kind)})</Typography.Text>
            </FormField>
          )}
          <FormField label="Currency" required hint="ISO currency code of the prices.">
            <LariCurrencySelect
              aria-label="Pricing currency"
              value={draft.currency}
              disabled={isSaving}
              onChange={(next) => setDraft((current) => ({ ...current, currency: next }))}
            />
          </FormField>
        </FormGrid>

        {tokenUnits.length > 0 && (
          <LariFormSection title="Token prices (per 1M tokens)">
            <FormGrid columns={2}>{tokenUnits.map(priceField)}</FormGrid>
          </LariFormSection>
        )}
        {perUnits.length > 0 && (
          <LariFormSection title="Per-unit prices (images, audio, video, requests)">
            <FormGrid columns={2}>{perUnits.map(priceField)}</FormGrid>
          </LariFormSection>
        )}
        {draft.kind === 'chat' && (
          <LariFormSection
            title="Long-context tiers"
            description="From the prompt size of a tier, its rates replace the base rates for the whole request. Leave empty when the price does not change with the prompt size."
          >
            {draft.tiers.map((tier, index) => (
              <FormGrid columns={2} key={index}>
                <FormField label={`Tier ${index + 1}: from prompt tokens`} required>
                  <Input
                    type="number"
                    min="1"
                    step="1"
                    aria-label={`Tier ${index + 1} prompt tokens`}
                    value={tier.minimumPromptTokens}
                    disabled={isSaving}
                    onChange={(event) => setTier(index, (current) => ({ ...current, minimumPromptTokens: event.target.value }))}
                  />
                </FormField>
                {TIER_UNITS.map((info) => (
                  <FormField key={info.unit} label={`Tier ${index + 1}: ${info.label}`} required={info.unit === 'per_1m_input_tokens' || info.unit === 'per_1m_output_tokens'} error={amountIssues[`tier-${index}-${info.unit}`]?.message ?? undefined}>
                    <LariDecimalInput
                      aria-label={`Tier ${index + 1} ${info.label}`}
                      value={tier.prices[info.unit] ?? ''}
                      disabled={isSaving}
                      onValueChange={(canonical) => setTier(index, (current) => ({ ...current, prices: { ...current.prices, [info.unit]: canonical } }))}
                      onInvalidChange={trackAmount(`tier-${index}-${info.unit}`)}
                    />
                  </FormField>
                ))}
                <Button onClick={() => setDraft((current) => ({ ...current, tiers: current.tiers.filter((_, position) => position !== index) }))}>
                  Remove tier {index + 1}
                </Button>
              </FormGrid>
            ))}
            <Button
              icon={<PlusOutlined />}
              disabled={isSaving}
              onClick={() => setDraft((current) => ({ ...current, tiers: [...current.tiers, { minimumPromptTokens: '', prices: {} }] }))}
            >
              Add long-context tier
            </Button>
          </LariFormSection>
        )}

        <FormField label="Why (note)" required hint="Recorded with the override and in the audit log; required.">
          <Input.TextArea
            aria-label="Why (note)"
            rows={2}
            maxLength={500}
            value={draft.note}
            disabled={isSaving}
            placeholder="E.g.: negotiated enterprise rate, self-hosted GPU cost, provider raised its price"
            onChange={(event) => setDraft((current) => ({ ...current, note: event.target.value }))}
          />
        </FormField>

        {isTokenKind(draft.kind) && (
          <Typography.Paragraph role="status" aria-label="Cost preview" className="pricing-preview">
            Cost of a {PREVIEW_INPUT_TOKENS / 1000}k-in / {PREVIEW_OUTPUT_TOKENS / 1000}k-out call:{' '}
            <strong>{before === null ? 'unknown' : formatPrice(before, row?.effective.currency ?? currency, locale)}</strong>
            {' → '}
            <strong>{after === null ? 'unknown' : formatPrice(after, currency, locale)}</strong>
          </Typography.Paragraph>
        )}
        {!isTokenKind(draft.kind) && (
          <Typography.Paragraph role="status" aria-label="Cost preview" className="pricing-preview">
            {mediaAfter === null ? (
              <>Cost of a typical call: <strong>unknown</strong> (enter a price {kindWithArticle(draft.kind)} model is billed by).</>
            ) : (
              <>
                Cost of {mediaAfter.description}:{' '}
                <strong>{mediaBefore === null ? 'unknown' : formatPrice(mediaBefore.cost, row?.effective.currency ?? currency, locale)}</strong>
                {' → '}
                <strong>{formatPrice(mediaAfter.cost, currency, locale)}</strong>
              </>
            )}
          </Typography.Paragraph>
        )}
        {(notOverridable.length > 0 || droppedBasis) && (
          <LariAlert tone="info">
            {notOverridable.length > 0 && `The table price of this model includes ${notOverridable.map((unit) => unitLabel(unit).toLowerCase()).join(', ')}, which ${kindWithArticle(row?.kind ?? draft.kind)} cost does not use, so ${notOverridable.length === 1 ? 'it is' : 'they are'} not copied into the override. `}
            {droppedBasis && 'The table lists more than one way of billing this model; the override starts from the first one the cost uses. '}
          </LariAlert>
        )}
        {showProblem && built.problem && <LariAlert tone="warning">{built.problem}</LariAlert>}
        <Typography.Text type="secondary" className="pricing-prose">
          An override replaces the whole table price: a cache rate left empty is billed at the input rate, and the table's long-context tiers do not apply unless you add them here.
        </Typography.Text>
      </Space>
    </Modal>
  );
}

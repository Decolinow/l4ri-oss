import { useCallback, useEffect, useState } from 'react';
import { Button, Typography } from 'antd';
import { DeleteOutlined, EditOutlined } from '@ant-design/icons';
import { useApiRequest } from '../../hooks/useApiRequest';
import { useAdminFormatters } from '../../hooks/useFormatters';
import { ApiRequestError } from '../../services/http/apiError';
import { LariAdminCard, LariAlert, LariDecimalInput } from '../../design-system/components';
import type { LariDecimalValidity } from '../../design-system/components/LariDecimalInput';
import { LariCurrencySelect } from '../../design-system/components/LariCurrencySelect';
import { LariDataTable } from '../../design-system/components/LariDataTable';
import { LariModal } from '../../design-system/components/LariModal';
import {
  LariFormField as FormField,
  LariFormGrid as FormGrid,
  LariFormFooter as FormFooter,
  describeMissingFields,
} from '../../design-system/components/LariForm';
import { ProviderModelFields } from './ProviderModelFields';
import type { ModuleStatus } from '../../types';
import { shownPrice, SOURCE_LABELS, type PriceSource } from './pricingModel';
import { useUsdToBrlRate } from '../../utils/reais';
import { t } from '../../i18n';

export interface EmbeddingModelRef { provider: string; modelId: string }

interface Override { id: string; provider: string; modelName: string; pricePer1M: number; currency: string }
interface Effective { provider: string; modelId: string; source: string; currency: string; inputPer1M?: number | null }
interface CatalogStatus { providers?: { provider: string; asOf: string; isStale: boolean }[] }

interface Row { key: string; provider: string; model: string; price: number | null; currency: string; source: string; override?: Override }
interface Draft { id?: string; provider: string; model: string; price: string; currency: string; fixed: boolean }

const ROUTE = '/api/admin/embedding-pricing/overrides';
const keyOf = (provider: string, model: string) => `${provider}/${model}`.toLowerCase();

/** A server without the route (404) or without the store (503) has no search price to show. */
const isAbsent = (error: unknown) => error instanceof ApiRequestError && (error.status === 404 || error.status === 503);

/**
 * The price of search (embedding) models: the one in force, where it comes from, and the adjustment kept for it, which
 * holds for the whole server.
 */
export function EmbeddingPricesSection({ models, modules, canEdit, onNotice }: {
  models: EmbeddingModelRef[];
  modules?: ModuleStatus[];
  canEdit: boolean;
  onNotice: (message: string) => void;
}) {
  const requestJson = useApiRequest();
  const { locale } = useAdminFormatters();
  const usdToBrl = useUsdToBrlRate();
  const [data, setData] = useState<{ overrides: Override[]; effective: Effective[] } | null>(null);
  const [stale, setStale] = useState<string[]>([]);
  const [problem, setProblem] = useState<string | null>(null);
  const [draft, setDraft] = useState<Draft | null>(null);
  const [draftProblem, setDraftProblem] = useState<string | null>(null);
  const [saving, setSaving] = useState(false);
  const [priceInput, setPriceInput] = useState<LariDecimalValidity>({ invalid: false, message: null });

  const load = useCallback(async () => {
    const overrides = await requestJson(ROUTE) as Override[];
    // The price in force and the age of the list are extra information: without them the adjustments are still shown.
    const effective = await requestJson('/api/admin/pricing/effective').catch(() => null) as { items?: Effective[] } | null;
    const catalog = await requestJson('/api/admin/pricing/catalog').catch(() => null) as CatalogStatus | null;
    setData({ overrides: Array.isArray(overrides) ? overrides : [], effective: effective?.items ?? [] });
    setStale((catalog?.providers ?? []).filter((provider) => provider.isStale).map((provider) => provider.provider));
  }, [requestJson]);

  useEffect(() => {
    load().catch((error) => {
      if (!isAbsent(error)) setProblem(error instanceof Error ? error.message : t('Failed to load the search prices.'));
    });
  }, [load]);

  if (!data) return problem ? <LariAlert tone="error">{problem}</LariAlert> : null;

  const byKey = new Map(data.overrides.map((override) => [keyOf(override.provider, override.modelName), override]));
  const rows: Row[] = models.map(({ provider, modelId }) => {
    const key = keyOf(provider, modelId);
    const override = byKey.get(key);
    byKey.delete(key);
    const effective = data.effective.find((item) => keyOf(item.provider, item.modelId) === key);
    return {
      key, provider, model: modelId, override,
      price: effective ? effective.inputPer1M ?? null : override?.pricePer1M ?? null,
      currency: effective?.currency ?? override?.currency ?? 'USD',
      source: effective?.source ?? (override ? 'override' : 'unknown'),
    };
  });
  for (const [key, override] of byKey) {
    rows.push({ key, provider: override.provider, model: override.modelName, price: override.pricePer1M, currency: override.currency, source: 'override', override });
  }
  const staleHere = stale.filter((provider) => rows.some((row) => row.provider === provider));

  const open = (next: Draft) => { setDraftProblem(null); setPriceInput({ invalid: false, message: null }); setDraft(next); };
  const openRow = (row: Row) => open({
    id: row.override?.id,
    provider: row.override?.provider ?? row.provider,
    model: row.override?.modelName ?? row.model,
    price: String(row.override?.pricePer1M ?? row.price ?? ''),
    currency: row.override?.currency ?? row.currency,
    fixed: true,
  });

  const price = draft ? Number(draft.price) : NaN;
  const priceValid = Boolean(draft?.price) && !priceInput.invalid && Number.isFinite(price) && price >= 0;

  const save = async () => {
    if (!draft || !priceValid) return;
    setSaving(true);
    setDraftProblem(null);
    try {
      await requestJson(draft.id ? `${ROUTE}/${draft.id}` : ROUTE, {
        method: draft.id ? 'PUT' : 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ provider: draft.provider.trim(), modelName: draft.model.trim(), pricePer1M: price, currency: draft.currency.trim() || 'USD' }),
      });
    } catch (error) {
      setDraftProblem(error instanceof ApiRequestError && error.status === 409
        ? t('There is already an adjustment for this provider and model. Change that one.')
        : error instanceof Error ? error.message : t('Failed to save the price.'));
      setSaving(false);
      // Someone else may have created it meanwhile: the list shows it behind the dialog.
      void load().catch(() => undefined);
      return;
    }
    setSaving(false);
    setDraft(null);
    onNotice(t('Search price saved. It holds for the next call.'));
    void load().catch(() => setProblem(t('The price was saved, but the list could not be reloaded. Refresh the page.')));
  };

  const remove = async (override: Override) => {
    setProblem(null);
    try {
      await requestJson(`${ROUTE}/${override.id}`, { method: 'DELETE' });
      onNotice(t('Adjustment removed: the table price holds again.'));
      await load();
    } catch (error) {
      setProblem(error instanceof Error ? error.message : t('Failed to remove.'));
    }
  };

  return (
    <LariAdminCard title={t('Search price (embeddings)')} description={t('What it costs to index and search documents and memories, per 1 million tokens. An adjustment holds for every organization of the server.')}>
      {problem && <LariAlert tone="error">{problem}</LariAlert>}
      {staleHere.length > 0 && (
        <LariAlert tone="warning">{t('The list prices of {providers} are old. Check them with the provider.', { providers: staleHere.join(', ') })}</LariAlert>
      )}
      <LariDataTable
        items={rows}
        getKey={(row) => row.key}
        getRowLabel={(row) => `${row.provider} / ${row.model}`}
        newLabel={t('Adjust another model')}
        onNew={canEdit ? () => open({ provider: '', model: '', price: '', currency: 'USD', fixed: false }) : undefined}
        emptyState={<span className="empty-state">{t('No search model has a price yet.')}</span>}
        rowActions={(row) => !canEdit ? [] : [
          { key: 'edit', label: row.override ? t('Change price') : t('Adjust price'), icon: <EditOutlined aria-hidden />, primary: true, onClick: () => openRow(row) },
          ...(row.override ? [{
            key: 'remove',
            label: t('Remove adjustment'),
            icon: <DeleteOutlined aria-hidden />,
            onClick: () => { void remove(row.override!); },
            confirm: {
              title: t('Remove this adjustment?'),
              description: t('{provider} / {model} goes back to its table price. Without one, its cost becomes unknown.', { provider: row.provider, model: row.model }),
              okText: t('Remove adjustment'),
            },
          }] : []),
        ]}
        columns={[
          { header: t('Model'), render: (row) => <Typography.Text>{`${row.provider} / ${row.model}`}</Typography.Text> },
          { header: t('Price in force'), kind: 'money', render: (row) => (row.price === null ? t('No price') : shownPrice(row.price, row.currency, locale, usdToBrl)) },
          { header: t('Source'), render: (row) => t(SOURCE_LABELS[row.source as PriceSource] ?? SOURCE_LABELS.unknown) },
        ]}
      />

      {draft && (
        <LariModal
          title={t('Search price')}
          onClose={() => !saving && setDraft(null)}
          footer={(
            <FormFooter
              onCancel={() => setDraft(null)}
              blockedReason={describeMissingFields([!draft.provider.trim() && t('Provider'), !draft.model.trim() && t('Model name'), !priceValid && t('Price')])}
            >
              <Button type="primary" loading={saving} disabled={!draft.provider.trim() || !draft.model.trim() || !priceValid} onClick={() => void save()}>
                {t('Save price')}
              </Button>
            </FormFooter>
          )}
        >
          {draftProblem && <LariAlert tone="error">{draftProblem}</LariAlert>}
          <FormGrid columns={2}>
            <ProviderModelFields
              providerModules={modules}
              provider={draft.provider}
              modelName={draft.model}
              kind="embedding"
              disabled={draft.fixed || saving}
              onChange={({ provider, modelName }) => setDraft({ ...draft, provider, model: modelName })}
            />
            <FormField label={t('Price per 1M tokens')} required error={priceInput.message ?? undefined}>
              <LariDecimalInput value={draft.price} disabled={saving} onValueChange={(next) => setDraft({ ...draft, price: next })} onInvalidChange={setPriceInput} />
            </FormField>
            <FormField label={t('Currency')}>
              <LariCurrencySelect value={draft.currency} disabled={saving} onChange={(currency) => setDraft({ ...draft, currency })} />
            </FormField>
          </FormGrid>
        </LariModal>
      )}
    </LariAdminCard>
  );
}

import React, { useEffect, useState } from 'react';
import { Flex, Input, Select } from 'antd';
import { LariSaveBar } from '../../design-system/components/LariSaveBar';
import {
  LariFormField as FormField,
  LariFormGrid as FormGrid,
  LariFormSection as FormSection,
} from '../../design-system/components/LariForm';
import { LariAlert } from '../../design-system/components/LariAlert';
import { LariLoader } from '../../design-system/components/LariLoader';
import { useAuth } from '../../app/AuthContext';
import { useApiRequest } from '../../hooks/useApiRequest';
import { invalidLimitLines } from './planLimitProblems';
import { AdminLoadFailure, useLoadFailure } from '../admin/loadFailure';
import { jsonBody, minutesToSpan, spanMinutes, type PlanLimits } from '../plans/plansApi';
import { LariUsdInput } from '../../design-system/components/LariUsdInput';
import { msg, t } from '../../i18n';
import { LariNumberInput } from '../../design-system/components/LariNumberInput';

const URL = '/api/lari/settings/plans';

/** A limit, its range (the server checks it too) and, for a time span, how many minutes its unit is. */
const FIELDS: readonly { name: string; label: string; min: number; max: number; unitMinutes?: number }[] = [
  { name: 'maxPlanCostUsd', label: msg('Cost limit'), min: 1, max: 200 },
  { name: 'maxPlanDuration', label: msg('Time limit (hours)'), min: 1 / 6, max: 168, unitMinutes: 60 },
  { name: 'maxTasks', label: msg('Most tasks in a plan'), min: 1, max: 100 },
  { name: 'maxParallelTasks', label: msg('Tasks at the same time'), min: 1, max: 10 },
  { name: 'maxAttemptsPerTask', label: msg('Attempts per task'), min: 1, max: 5 },
  { name: 'maxContinuationsPerAttempt', label: msg('Continuations per attempt'), min: 0, max: 5 },
  { name: 'maxInfraRetries', label: msg('Retries after a server failure'), min: 0, max: 10 },
  { name: 'maxReplans', label: msg('Times the planner may change a plan'), min: 0, max: 10 },
  { name: 'taskStallTimeout', label: msg('Stalled task timeout (minutes)'), min: 5, max: 360, unitMinutes: 1 },
  { name: 'questionTimeout', label: msg('Time to answer a question (hours)'), min: 1, max: 168, unitMinutes: 60 },
  { name: 'autoApproveUnderUsd', label: msg('Start without approval up to'), min: 0, max: 50 },
  { name: 'advisorMaxUsesPerTask', label: msg('Advisor questions per task'), min: 1, max: 10 },
];

/** `GET api/lari/settings/plans`; the same values without the ceiling are written back with the version that was read. */
interface Settings { defaults: PlanLimits; approvalMode: string; version: number; ceiling: PlanLimits }

export function PlanLimitsCard({ onNotice, onError }: { onNotice: (message: string) => void; onError: (message: string | null) => void }) {
  const request = useApiRequest();
  const { apiFetch } = useAuth();
  const loadFailure = useLoadFailure();
  const [settings, setSettings] = useState<Settings | null>(null);
  // The values as stored, to tell an edited form from a saved one and to go back to.
  const [stored, setStored] = useState<Settings | null>(null);
  const [saving, setSaving] = useState(false);
  const [message, setMessage] = useState<string | null>(null);
  const [problems, setProblems] = useState<string[]>([]);

  useEffect(() => {
    let active = true;
    request(URL)
      .then((data) => {
        if (!active) return;
        setSettings(data as Settings);
        setStored(data as Settings);
      })
      .catch((error) => { if (active) loadFailure.fail(error); });
    return () => { active = false; };
  }, [loadFailure.attempt, loadFailure.fail, request]);

  if (loadFailure.failure) {
    return <AdminLoadFailure error={loadFailure.failure.error} subject={t('Plan limits')} onRetry={loadFailure.retry} />;
  }
  if (!settings) return <LariLoader variant="page" label={t('Loading plan limits…')} />;

  const { defaults: limits, ceiling, approvalMode } = settings;
  const dirty = JSON.stringify(settings) !== JSON.stringify(stored);
  const change = (patch: Record<string, unknown>) => {
    setSettings({ ...settings, defaults: { ...limits, ...patch } });
  };

  const save = async () => {
    setSaving(true);
    setMessage(null);
    setProblems([]);
    onError(null);
    try {
      const { defaults, approvalMode: mode, version } = settings;
      // A refusal lists every limit out of range, so the answer is read here and not reduced to its one sentence.
      const saved = await (async () => {
        const response = await apiFetch(URL, jsonBody('PUT', { defaults, approvalMode: mode, version }));
        const body = await response.json().catch(() => ({})) as Record<string, unknown>;
        if (response.ok) return body as unknown as Settings;
        const lines = invalidLimitLines(body.problems, FIELDS);
        setProblems(lines);
        throw new Error(lines.length > 0 ? t('Check these limits:') : String(body.message ?? t('Failed to save.')));
      })();
      setSettings(saved);
      setStored(saved);
      onNotice(t('Plan limits saved.'));
    } catch (error) {
      setMessage(error instanceof Error ? error.message : t('Failed to save.'));
    } finally {
      setSaving(false);
    }
  };

  return (
    <Flex vertical gap="large">
      <FormSection variant="card" title={t('Plan limits')} description={t('Defaults of every new plan in this organization.')}>
        <Flex vertical gap="middle">
          {message && (
            <LariAlert>
              {message}
              {problems.length > 0 && <ul>{problems.map((line) => <li key={line}>{line}</li>)}</ul>}
            </LariAlert>
          )}
          <FormField label={t('Plan approval')}>
            <Select
              aria-label={t('Plan approval')}
              value={approvalMode}
              options={[
                { value: 'Always', label: t('Always ask') },
                { value: 'WhenRisky', label: t('Ask only when it writes, needs a person or costs more') },
                { value: 'Never', label: t('Never ask') },
              ]}
              onChange={(value) => setSettings({ ...settings, approvalMode: value })}
            />
          </FormField>
          <FormGrid columns={2}>
            {FIELDS.map((field) => {
              const raw = limits[field.name];
              const value = field.unitMinutes ? spanMinutes(raw as string) / field.unitMinutes : raw as number;
              const top = !field.unitMinutes ? Math.min(field.max, ceiling[field.name] as number) : field.max;
              return (
                <FormField key={field.name} label={t(field.label)}>
                  {field.name.endsWith('Usd') ? (
                    <LariUsdInput aria-label={t(field.label)} min={field.min} max={top} value={value} onChange={(next) => next !== null && change({ [field.name]: next })} />
                  ) : <LariNumberInput
                    aria-label={t(field.label)}
                    min={field.min}
                    max={top}
                    value={value}
                    onChange={(next) => next !== null && change({ [field.name]: field.unitMinutes ? minutesToSpan(next * field.unitMinutes) : next })}
                  />}
                </FormField>
              );
            })}
            <FormField label={t('Planner model')}>
              <Input aria-label={t('Planner model')} value={limits.plannerModel ?? ''} onChange={(e) => change({ plannerModel: e.target.value })} />
            </FormField>
            <FormField label={t('Reviewer model')} hint={t('Empty uses the model of the agent that did the task.')}>
              <Input aria-label={t('Reviewer model')} value={limits.verifierModel ?? ''} onChange={(e) => change({ verifierModel: e.target.value || null })} />
            </FormField>
            <FormField label={t('Advisor model')} hint={t('A stronger model that agents may ask during a task. Empty turns it off. It adds cost.')}>
              <Input aria-label={t('Advisor model')} value={limits.advisorModel ?? ''} onChange={(e) => change({ advisorModel: e.target.value || null })} />
            </FormField>
          </FormGrid>
        </Flex>
      </FormSection>
      <LariSaveBar
        section={t('Plans')}
        dirty={dirty}
        saving={saving}
        onSave={() => void save()}
        onDiscard={() => { setSettings(stored); setMessage(null); setProblems([]); }}
      />
    </Flex>
  );
}

import React, { useEffect, useState } from 'react';
import { useApiRequest } from '../../hooks/useApiRequest';
import { AdminLoadFailure, useLoadFailure } from '../admin/loadFailure';
import type { DefaultAgentContextSettings } from '../../types';
import { LariFormFooter as FormFooter, LariFormSection as FormSection } from '../../design-system/components/LariForm';
import { LariSettingToggle } from '../../design-system/components/LariSettingToggle';
import { Button, Flex } from 'antd';
import { LariAlert } from '../../design-system/components/LariAlert';
import { LariLoader } from '../../design-system/components/LariLoader';
import { SaveOutlined } from '@ant-design/icons';
import { msg, t } from '../../i18n';

const defaultSettings: DefaultAgentContextSettings = {
  enabled: true,
  includeRoutingCatalog: true,
  includeRagCollections: true,
  includeWorkspaceInventory: true,
  includeRetrievalGuidance: true,
};

export function ContextSettingsTab({
  onNotice,
  onError,
}: {
  onNotice: (message: string) => void;
  onError: (message: string | null) => void;
}) {
  const requestJson = useApiRequest();
  const loadFailure = useLoadFailure();
  const [settings, setSettings] = useState<DefaultAgentContextSettings>(defaultSettings);
  const [isLoading, setIsLoading] = useState(true);
  const [isSaving, setIsSaving] = useState(false);
  // The values as stored, to tell an edited form from a saved one.
  const [savedState, setSavedState] = useState(() => JSON.stringify(defaultSettings));
  const isDirty = JSON.stringify(settings) !== savedState;

  useEffect(() => {
    let active = true;
    setIsLoading(true);
    requestJson('/api/admin/context-settings')
      .then((data) => {
        if (!active) return;
        const loaded = { ...defaultSettings, ...(data as Partial<DefaultAgentContextSettings>) };
        setSettings(loaded);
        setSavedState(JSON.stringify(loaded));
      })
      .catch((error) => {
        if (active) loadFailure.fail(error);
      })
      .finally(() => {
        if (active) setIsLoading(false);
      });
    return () => { active = false; };
  }, [loadFailure.attempt, loadFailure.fail, requestJson]);

  const saveSettings = async () => {
    setIsSaving(true);
    onError(null);
    try {
      const saved = await requestJson('/api/admin/context-settings', {
        method: 'PUT',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(settings),
      });
      const next = { ...defaultSettings, ...(saved as Partial<DefaultAgentContextSettings>) };
      setSettings(next);
      setSavedState(JSON.stringify(next));
      onNotice(t('Context settings saved.'));
    } catch (error) {
      onError(error instanceof Error ? error.message : t('Failed to save context settings.'));
    } finally {
      setIsSaving(false);
    }
  };

  if (isLoading) {
    return <LariLoader variant="page" label={t('Loading context settings…')} />;
  }

  if (loadFailure.failure) {
    return <AdminLoadFailure error={loadFailure.failure.error} subject={t('Context settings')} onRetry={loadFailure.retry} />;
  }

  return (
    <Flex vertical gap="large">
      <FormSection
        variant="card"
        title={t('Intelligent context for Lari')}
        description={t('Control which safe, permission-filtered context metadata is assembled for the platform orchestrator.')}
      >
        <Flex vertical gap="middle">
          {[
            [msg('Enable intelligent context'), msg("Adds routing, retrieval and workspace guidance to Lari's private system context."), 'enabled'],
            [msg('Include first-level agent catalog'), msg('Shows only agents that are not delegated by another visible agent.'), 'includeRoutingCatalog'],
            [msg('Include authorized RAG collections'), msg('Lists collection names and descriptions only when the current user can use the retrieval capability.'), 'includeRagCollections'],
            [msg('Include workspace inventory'), msg('Provides file and folder counts so Lari prefers knowledge sources before inspecting files.'), 'includeWorkspaceInventory'],
            [msg('Include retrieval guidance'), msg('Explains when to prefer shared knowledge, personal memory or the workspace.'), 'includeRetrievalGuidance'],
          ].map(([label, description, key]) => (
            <LariSettingToggle
              key={key}
              title={t(label)}
              description={t(description)}
              checked={settings[key as keyof DefaultAgentContextSettings] as boolean}
              disabled={key !== 'enabled' && !settings.enabled}
              onChange={(checked) => setSettings({ ...settings, [key]: checked })}
            />
          ))}
        </Flex>
        <LariAlert tone="note" className="context-settings__note">
          {t('Tool visibility still follows the configured exposure mode. In permitted-only mode unauthorized capabilities are omitted; in always mode they may be visible but are denied again at execution. Collection names are never injected when the user cannot use retrieval.')}
        </LariAlert>
      </FormSection>
      <FormFooter sticky blockedReason={isDirty ? undefined : t('No changes to save.')}>
        <Button type="primary" icon={<SaveOutlined aria-hidden />} onClick={saveSettings} loading={isSaving} disabled={!isDirty}>{t('Save context settings')}</Button>
      </FormFooter>
    </Flex>
  );
}

export default ContextSettingsTab;







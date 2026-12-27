import React, { useEffect, useState } from 'react';
import { Alert, Flex, Radio, Typography } from 'antd';
import { LariSaveBar } from '../../design-system/components/LariSaveBar';
import {
  LariFormField as FormField,
  LariFormGrid as FormGrid,
  LariFormSection as FormSection,
} from '../../design-system/components/LariForm';
import { LariAlert } from '../../design-system/components/LariAlert';
import { LariComboSelect } from '../../design-system/components/LariComboSelect';
import { LariLoader } from '../../design-system/components/LariLoader';
import { useApiRequest } from '../../hooks/useApiRequest';
import { ChatClientSelect, chatClientOptions } from '../admin/ChatClientSelect';
import { AdminLoadFailure, useLoadFailure } from '../admin/loadFailure';
import type { ImageInputMode, ModuleModelOption, ModuleModelOptionsResponse, ModuleStatus, TenantImageInputSettings } from '../../types';
import { msg, t } from '../../i18n';

const MODE_OPTIONS: readonly { value: ImageInputMode; title: string; description: string }[] = [
  {
    value: 'Native',
    title: msg('Send the image to the chat model'),
    description: msg('The image goes straight to the model that answers, when that model can view images. Otherwise the agent is told it cannot see the image.'),
  },
  {
    value: 'DescribeOnAttach',
    title: msg('Describe the image automatically with a vision model and inject the text'),
    description: msg('Every attached image is described once by the vision model below and the text is added to the conversation. The chat model never receives the picture, so any model can be used.'),
  },
  {
    value: 'ToolOnly',
    title: msg('Let the agent decide: only when it calls analyze_image'),
    description: msg('Nothing is analyzed when the image is attached. The agent knows the image exists and calls the analyze_image tool only if it needs to see it.'),
  },
];

const defaultSettings: TenantImageInputSettings = { mode: 'Native', visionClientName: null, visionModelId: null };

/** The vision fields apply to automatic descriptions and to the analyze_image tool, never to the native mode. */
const usesVisionModel = (mode: ImageInputMode) => mode !== 'Native';

const normalize = (loaded: Partial<TenantImageInputSettings> | null | undefined): TenantImageInputSettings => ({
  mode: loaded?.mode === 'DescribeOnAttach' || loaded?.mode === 'ToolOnly' ? loaded.mode : 'Native',
  visionClientName: loaded?.visionClientName || null,
  visionModelId: loaded?.visionModelId || null,
});

export function ImageInputSettingsCard({
  modules,
  onNotice,
  onError,
}: {
  /** The module list, to offer the enabled model providers as vision clients. Without it the client is typed. */
  modules?: ModuleStatus[];
  onNotice: (message: string) => void;
  onError: (message: string | null) => void;
}) {
  const requestJson = useApiRequest();
  const loadFailure = useLoadFailure();
  const [settings, setSettings] = useState<TenantImageInputSettings>(defaultSettings);
  // The values as stored, to tell an edited form from a saved one.
  const [stored, setStored] = useState<TenantImageInputSettings>(defaultSettings);
  const [isLoading, setIsLoading] = useState(true);
  const [isSaving, setIsSaving] = useState(false);
  const [message, setMessage] = useState<string | null>(null);
  const [catalog, setCatalog] = useState<{ client: string; models: ModuleModelOption[] } | null>(null);

  const clientOptions = chatClientOptions(modules);
  // Only an enabled model provider has a catalog to read; the agent's own client and a typed one do not.
  const catalogClient = usesVisionModel(settings.mode)
    ? clientOptions?.find((option) => option.value === settings.visionClientName)?.value
    : undefined;
  const loadedCatalog = catalog?.client === catalogClient ? catalog : null;

  useEffect(() => {
    if (!catalogClient) return;
    let active = true;
    const show = (models: ModuleModelOption[]) => {
      if (active) setCatalog({ client: catalogClient, models });
    };
    requestJson(`/api/admin/modules/${encodeURIComponent(catalogClient)}/model-options?kind=chat`)
      .then((data: ModuleModelOptionsResponse) => show(data.available ? data.models : []))
      .catch(() => show([]));
    return () => { active = false; };
  }, [catalogClient, requestJson]);

  useEffect(() => {
    let active = true;
    setIsLoading(true);
    requestJson('/api/admin/image-input-settings')
      .then((data) => {
        if (!active) return;
        const next = normalize(data as Partial<TenantImageInputSettings>);
        setSettings(next);
        setStored(next);
      })
      .catch((error) => {
        if (active) loadFailure.fail(error);
      })
      .finally(() => {
        if (active) setIsLoading(false);
      });
    return () => { active = false; };
  }, [loadFailure.attempt, loadFailure.fail, requestJson]);

  const save = async () => {
    setIsSaving(true);
    setMessage(null);
    onError(null);
    try {
      const body: TenantImageInputSettings = usesVisionModel(settings.mode)
        ? {
          mode: settings.mode,
          visionClientName: settings.visionClientName?.trim() || null,
          visionModelId: settings.visionModelId?.trim() || null,
        }
        : { mode: settings.mode, visionClientName: null, visionModelId: null };
      const saved = await requestJson('/api/admin/image-input-settings', {
        method: 'PUT',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(body),
      });
      const next = normalize(saved as Partial<TenantImageInputSettings>);
      setSettings(next);
      setStored(next);
      onNotice(t('Image settings saved.'));
    } catch (error) {
      setMessage(error instanceof Error ? error.message : t('Failed to save image settings.'));
    } finally {
      setIsSaving(false);
    }
  };

  const isDirty = settings.mode !== stored.mode
    || settings.visionClientName !== stored.visionClientName
    || settings.visionModelId !== stored.visionModelId;

  if (isLoading) return <LariLoader variant="page" label={t('Loading image settings…')} />;
  if (loadFailure.failure) {
    return <AdminLoadFailure error={loadFailure.failure.error} subject={t('Image settings')} onRetry={loadFailure.retry} />;
  }

  return (
    <Flex vertical gap="large">
      <FormSection
        variant="card"
        title={t('Images attached to messages')}
        description={t('How an image a person attaches to a chat message reaches the agent. Applies to every agent in this organization.')}
      >
        <Flex vertical gap="middle">
          {message && <Alert type="error" showIcon role="alert" message={message} />}
          <Radio.Group
            aria-label={t('Image input mode')}
            value={settings.mode}
            onChange={(event) => setSettings({ ...settings, mode: event.target.value as ImageInputMode })}
          >
            <Flex vertical gap="middle">
              {MODE_OPTIONS.map((option) => (
                <Radio key={option.value} value={option.value}>
                  <Flex vertical>
                    <Typography.Text strong>{t(option.title)}</Typography.Text>
                    <Typography.Text type="secondary">{t(option.description)}</Typography.Text>
                  </Flex>
                </Radio>
              ))}
            </Flex>
          </Radio.Group>
          {usesVisionModel(settings.mode) && (
            <>
              <FormGrid columns={2}>
                <FormField
                  label={t('Vision client')}
                  hint={t("The model provider that analyzes images, for automatic descriptions and for analyze_image. Leave empty to use the agent's own client.")}
                >
                  <ChatClientSelect
                    aria-label={t('Vision client')}
                    value={settings.visionClientName}
                    options={clientOptions}
                    placeholder={t("The agent's own client")}
                    // A model belongs to its provider: picking another provider from the list clears the model.
                    onChange={(visionClientName) => setSettings({ ...settings, visionClientName, visionModelId: clientOptions?.length ? null : settings.visionModelId })}
                  />
                </FormField>
                <FormField
                  label={t('Vision model')}
                  hint={t("Must be able to read images. Leave empty to use the agent's own model.")}
                >
                  <LariComboSelect
                    aria-label={t('Vision model')}
                    value={settings.visionModelId ?? ''}
                    options={(loadedCatalog?.models ?? []).map((model) => ({
                      value: model.id,
                      label: model.name && model.name !== model.id ? `${model.name} (${model.id})` : model.id,
                    }))}
                    loading={Boolean(catalogClient) && !loadedCatalog}
                    allowClear
                    customLabel={t('Custom model id…')}
                    customPlaceholder={t('Model id')}
                    placeholder={t("The agent's own model")}
                    onChange={(visionModelId) => setSettings({ ...settings, visionModelId: visionModelId || null })}
                  />
                </FormField>
              </FormGrid>
              <LariAlert tone="note">
                {t("With this option the image goes to the vision provider configured here (the agent's own provider when the client is left empty), not only to the model that answers. Check that its data terms suit the images your people attach.")}
              </LariAlert>
            </>
          )}
        </Flex>
      </FormSection>
      <LariSaveBar section={t('Images')} dirty={isDirty} saving={isSaving} onSave={() => void save()} onDiscard={() => { setSettings(stored); setMessage(null); }} />
    </Flex>
  );
}

export default ImageInputSettingsCard;

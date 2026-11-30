import React, { useState } from 'react';
import {
  LariFormField as FormField,
  LariFormFooter as FormFooter,
  LariFormSection as FormSection,
} from '../../design-system/components/LariForm';
import { useApiRequest } from '../../hooks/useApiRequest';
import { AdminAgent, SystemSettings } from '../../types';
import { AccessProfileSelect, ADMINISTRATOR_PROFILE_ID } from '../admin-access-profiles/AccessProfileSelect';
import { useAccessProfiles } from '../admin-access-profiles/useAccessProfiles';
import { PERMISSIONS } from '../admin/adminPermissions';
import { useCanUse } from '../admin/useCanUse';
import { LariSettingToggle } from '../../design-system/components/LariSettingToggle';
import { Button, Flex, Select, Tag, Typography } from 'antd';
import { SaveOutlined } from '@ant-design/icons';

/**
 * What "Save registration settings" sends. The request type is closed: only these members are accepted, so the whole
 * settings object is never sent. The regional values have their own Save on the Regional tab, and `defaultProfileIds` travels
 * only when the person may manage profiles (the server refuses it otherwise).
 */
export function registrationPayload(settings: SystemSettings, includeProfiles: boolean) {
  return {
    selfRegistrationEnabled: settings.selfRegistrationEnabled,
    passwordRegistrationEnabled: settings.passwordRegistrationEnabled,
    googleAuthenticationEnabled: settings.googleAuthenticationEnabled,
    gitHubAuthenticationEnabled: settings.gitHubAuthenticationEnabled,
    defaultAgentId: settings.defaultAgentId ?? null,
    ...(includeProfiles ? { defaultProfileIds: settings.defaultProfileIds ?? [] } : {}),
  };
}

function editableState(settings: SystemSettings): string {
  return JSON.stringify(registrationPayload(settings, true));
}

export function SettingsTab({
  settings,
  onSettingsChange,
  onNotice,
  onError,
  agents,
}: {
  settings: SystemSettings;
  onSettingsChange: (settings: SystemSettings) => void;
  onNotice: (message: string) => void;
  onError: (message: string | null) => void;
  agents: AdminAgent[];
}) {
  const canManageProfiles = useCanUse()(PERMISSIONS.profilesManage);
  const accessProfiles = useAccessProfiles(canManageProfiles);
  const requestJson = useApiRequest();
  const [isSaving, setIsSaving] = useState(false);
  const [savedState, setSavedState] = useState(() => editableState(settings));
  const isDirty = editableState(settings) !== savedState;

  const saveSettings = async () => {
    setIsSaving(true);
    onError(null);
    try {
      const saved = (await requestJson('/api/admin/settings', {
        method: 'PUT',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(registrationPayload(settings, canManageProfiles)),
      })) as SystemSettings;
      onSettingsChange(saved);
      setSavedState(editableState(saved));
      onNotice('Settings saved.');
    } catch (error) {
      onError(error instanceof Error ? error.message : 'Failed to save.');
    } finally {
      setIsSaving(false);
    }
  };

  return (
    <Flex vertical gap="large">
      <FormSection variant="card" title="Registration and identity" description="Define how new users join this tenant.">
        <Flex vertical gap="middle">
          <LariSettingToggle
            title="Allow new registrations"
            description="Enables creating local or external profiles."
            checked={settings.selfRegistrationEnabled}
            onChange={(checked) => onSettingsChange({ ...settings, selfRegistrationEnabled: checked })}
          />
          <LariSettingToggle
            title="Username and password"
            description="Shows the registration form with local credentials."
            checked={settings.passwordRegistrationEnabled}
            disabled={!settings.selfRegistrationEnabled}
            onChange={(checked) => onSettingsChange({ ...settings, passwordRegistrationEnabled: checked })}
          />
          <LariSettingToggle
            title="Google"
            description={settings.googleConfigured ? 'OAuth configured and ready to enable.' : 'Set the Google credentials on the server.'}
            checked={settings.googleAuthenticationEnabled}
            disabled={!settings.googleConfigured}
            onChange={(checked) => onSettingsChange({ ...settings, googleAuthenticationEnabled: checked })}
          />
          <LariSettingToggle
            title="GitHub"
            description={settings.gitHubConfigured ? 'OAuth configured and ready to enable.' : 'Set the GitHub credentials on the server.'}
            checked={settings.gitHubAuthenticationEnabled}
            disabled={!settings.gitHubConfigured}
            onChange={(checked) => onSettingsChange({ ...settings, gitHubAuthenticationEnabled: checked })}
          />
        </Flex>
      </FormSection>

      <FormSection variant="card" title="Initial access" description="Applied only to new registrations.">
        <Flex vertical gap="middle">
          {canManageProfiles ? (
            <FormField label="Default access profiles" hint="The profiles every new user starts with. Administrator is not offered here.">
              <AccessProfileSelect
                aria-label="Default access profiles"
                profiles={accessProfiles.profiles}
                excludeIds={[ADMINISTRATOR_PROFILE_ID]}
                value={settings.defaultProfileIds ?? []}
                onChange={(values) => onSettingsChange({ ...settings, defaultProfileIds: values })}
              />
            </FormField>
          ) : (
            <FormField label="Default access profiles" hint="You need permission to manage access profiles to change these.">
              <Flex gap={4} wrap aria-label="Default access profiles">
                {(settings.defaultProfileIds ?? []).length > 0
                  ? (settings.defaultProfileIds ?? []).map((id) => <Tag key={id}>{id}</Tag>)
                  : <Typography.Text type="secondary">None</Typography.Text>}
              </Flex>
            </FormField>
          )}
          <FormField label="Default agent" hint="When unset, Automatic uses the enabled agent named DefaultAgent.">
            <Select aria-label="Default agent" value={settings.defaultAgentId || undefined} allowClear placeholder="Automatic fallback (DefaultAgent)" options={agents.filter((agent) => agent.isEnabled).map((agent) => ({ value: agent.id, label: agent.name }))} onChange={(value) => onSettingsChange({ ...settings, defaultAgentId: value || null })} />
          </FormField>
        </Flex>
      </FormSection>

      <FormFooter sticky blockedReason={isDirty ? undefined : 'No changes to save.'}>
        <Button type="primary" icon={<SaveOutlined />} onClick={saveSettings} loading={isSaving} disabled={!isDirty}>
          Save registration settings
        </Button>
      </FormFooter>
    </Flex>
  );
}

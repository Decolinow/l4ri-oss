import React, { useEffect, useState } from 'react';
import { Alert, Button, Input, Radio, Select } from 'antd';
import { useAuth } from '../../app/AuthContext';
import {
  DEFAULT_PREFERENCES,
  REGIONAL_LOCALES,
  resetPreferences,
  useUserPreferences,
  type UserPreferences,
} from '../../app/preferences/userPreferences';
import { usePreferencesSyncStatus, type PreferencesSyncStatus } from '../../app/preferences/serverPreferences';
import { LariAdminCard } from '../../design-system/components/LariAdminCard';
import { LariFormField, LariFormFooter, describeMissingFields } from '../../design-system/components/LariForm';
import { LariPageHeader } from '../../design-system/layouts/LariPageHeader';
import { useLariTheme, type LariThemePreference } from '../../design-system/theme';
import type { AuthenticationResult } from '../../types';

/** The same minimum as registration. */
export const PASSWORD_MIN_LENGTH = 8;
export const DISPLAY_NAME_MAX_LENGTH = 80;

interface ApiProblem {
  message?: string;
  code?: string;
}

async function readProblem(response: Response): Promise<ApiProblem> {
  try {
    return (await response.json()) as ApiProblem;
  } catch {
    return {};
  }
}

/** A host that does not implement an account route answers 404, 405 or 501: say so instead of failing like a fault. */
const isUnavailable = (status: number) => status === 404 || status === 405 || status === 501;

type Outcome = { tone: 'success' | 'error'; text: string } | null;

function Notice({ outcome }: { outcome: Outcome }) {
  if (!outcome) return null;
  return (
    <Alert
      className="preferences-page__notice"
      type={outcome.tone}
      showIcon
      message={outcome.text}
      role={outcome.tone === 'error' ? 'alert' : 'status'}
    />
  );
}

function UnavailableNotice({ what }: { what: string }) {
  return (
    <Alert
      className="preferences-page__notice"
      type="info"
      showIcon
      message="Not available on this host"
      description={`This host does not offer ${what}. Ask an administrator to change it for you.`}
    />
  );
}

function ProfileSection() {
  const { profile, apiFetch, refreshProfile } = useAuth();
  const current = profile?.displayName ?? '';
  const [name, setName] = useState(current);
  const [saving, setSaving] = useState(false);
  const [outcome, setOutcome] = useState<Outcome>(null);
  const [unavailable, setUnavailable] = useState(false);

  useEffect(() => { setName(current); }, [current]);

  const trimmed = name.trim();
  const invalid = trimmed.length === 0 || trimmed.length > DISPLAY_NAME_MAX_LENGTH;
  const unchanged = trimmed === current;

  const save = async (event: React.FormEvent) => {
    event.preventDefault();
    if (invalid || unchanged || saving) return;
    setSaving(true);
    setOutcome(null);
    try {
      const response = await apiFetch('/api/auth/me', {
        method: 'PATCH',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ displayName: trimmed }),
      });
      if (isUnavailable(response.status)) {
        setUnavailable(true);
      } else if (!response.ok) {
        const problem = await readProblem(response);
        setOutcome({ tone: 'error', text: problem.message || 'Could not save your name. Try again.' });
      } else {
        await refreshProfile().catch(() => undefined);
        setOutcome({ tone: 'success', text: 'Your name was saved.' });
      }
    } catch {
      setOutcome({ tone: 'error', text: 'Could not reach the server. Try again.' });
    } finally {
      setSaving(false);
    }
  };

  return (
    <LariAdminCard title="Profile" description="How your name appears to you and in the audit trail. Your e-mail, user name and access are managed by an administrator.">
      {unavailable ? <UnavailableNotice what="changing the display name" /> : (
        <form className="preferences-page__form" onSubmit={save} noValidate>
          <LariFormField
            label="Display name"
            required
            hint={`Up to ${DISPLAY_NAME_MAX_LENGTH} characters.`}
            error={trimmed.length > DISPLAY_NAME_MAX_LENGTH ? `Use at most ${DISPLAY_NAME_MAX_LENGTH} characters.` : undefined}
          >
            <Input value={name} onChange={(event) => setName(event.target.value)} autoComplete="name" maxLength={DISPLAY_NAME_MAX_LENGTH + 20} />
          </LariFormField>
          <Notice outcome={outcome} />
          <LariFormFooter
            blockedReason={trimmed.length === 0
              ? describeMissingFields(['Display name'])
              : trimmed.length > DISPLAY_NAME_MAX_LENGTH
                ? `Use at most ${DISPLAY_NAME_MAX_LENGTH} characters.`
                : unchanged ? 'No changes to save.' : undefined}
          >
            <Button type="primary" htmlType="submit" loading={saving} disabled={invalid || unchanged}>Save name</Button>
          </LariFormFooter>
        </form>
      )}
    </LariAdminCard>
  );
}

function PasswordSection() {
  const { apiFetch, adoptSession } = useAuth();
  const [currentPassword, setCurrentPassword] = useState('');
  const [newPassword, setNewPassword] = useState('');
  const [confirmation, setConfirmation] = useState('');
  const [saving, setSaving] = useState(false);
  const [outcome, setOutcome] = useState<Outcome>(null);
  const [currentError, setCurrentError] = useState<string | undefined>();
  const [newError, setNewError] = useState<string | undefined>();
  const [unavailable, setUnavailable] = useState(false);
  const [noLocalPassword, setNoLocalPassword] = useState(false);

  const mismatch = confirmation.length > 0 && confirmation !== newPassword;
  const tooShort = newPassword.length > 0 && newPassword.length < PASSWORD_MIN_LENGTH;
  const sameAsCurrent = newPassword.length > 0 && newPassword === currentPassword;
  const ready = currentPassword.length > 0 && newPassword.length >= PASSWORD_MIN_LENGTH
    && confirmation === newPassword && !sameAsCurrent;

  const submit = async (event: React.FormEvent) => {
    event.preventDefault();
    if (!ready || saving) return;
    setSaving(true);
    setOutcome(null);
    setCurrentError(undefined);
    setNewError(undefined);
    try {
      const response = await apiFetch('/api/auth/me/password', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ currentPassword, newPassword }),
      });
      if (isUnavailable(response.status)) {
        setUnavailable(true);
      } else if (response.ok) {
        // The API revoked every session, this one included, and issued a fresh one: adopt it so the user stays signed in.
        adoptSession((await response.json()) as AuthenticationResult);
        setOutcome({ tone: 'success', text: 'Your password was changed. Your other sessions were signed out.' });
        setCurrentPassword('');
        setNewPassword('');
        setConfirmation('');
      } else if (response.status === 429) {
        setOutcome({ tone: 'error', text: 'Too many attempts. Wait a moment and try again.' });
      } else {
        const problem = await readProblem(response);
        if (problem.code === 'no_local_password') setNoLocalPassword(true);
        else if (problem.code === 'invalid_current_password' || response.status === 403) {
          setCurrentError(problem.message || 'The current password is not correct.');
        } else if (response.status === 400) {
          setNewError(problem.message || 'The new password does not meet the policy.');
        } else {
          setOutcome({ tone: 'error', text: problem.message || 'Could not change the password. Try again.' });
        }
      }
    } catch {
      setOutcome({ tone: 'error', text: 'Could not reach the server. Try again.' });
    } finally {
      setSaving(false);
    }
  };

  return (
    <LariAdminCard
      title="Password"
      description={`Use at least ${PASSWORD_MIN_LENGTH} characters, different from your current password. Changing it signs you out of your other browsers and devices.`}
    >
      {unavailable ? <UnavailableNotice what="changing the password" /> : noLocalPassword ? (
        <Alert type="info" showIcon className="preferences-page__notice" message="This account signs in with an external provider and has no local password." />
      ) : (
        <form className="preferences-page__form" onSubmit={submit} noValidate>
          <LariFormField label="Current password" required error={currentError}>
            <Input.Password value={currentPassword} onChange={(event) => setCurrentPassword(event.target.value)} autoComplete="current-password" />
          </LariFormField>
          <LariFormField
            label="New password"
            required
            hint={`At least ${PASSWORD_MIN_LENGTH} characters.`}
            error={newError ?? (tooShort ? `Use at least ${PASSWORD_MIN_LENGTH} characters.` : sameAsCurrent ? 'The new password must be different from the current one.' : undefined)}
          >
            <Input.Password value={newPassword} onChange={(event) => setNewPassword(event.target.value)} autoComplete="new-password" />
          </LariFormField>
          <LariFormField label="Confirm new password" required error={mismatch ? 'The passwords do not match.' : undefined}>
            <Input.Password value={confirmation} onChange={(event) => setConfirmation(event.target.value)} autoComplete="new-password" />
          </LariFormField>
          <Notice outcome={outcome} />
          <LariFormFooter
            blockedReason={ready ? undefined : describeMissingFields([
              currentPassword.length === 0 && 'Current password',
              newPassword.length === 0 && 'New password',
              newPassword.length > 0 && confirmation.length === 0 && 'Confirm new password',
            ]) ?? (tooShort || sameAsCurrent || mismatch ? 'Fix the highlighted fields to continue.' : undefined)}
          >
            <Button type="primary" htmlType="submit" loading={saving} disabled={!ready}>Change password</Button>
          </LariFormFooter>
        </form>
      )}
    </LariAdminCard>
  );
}

function Choice<T extends string>({
  label,
  hint,
  value,
  options,
  onChange,
}: {
  label: string;
  hint?: string;
  value: T;
  options: readonly { value: T; label: string }[];
  onChange: (value: T) => void;
}) {
  return (
    <LariFormField label={label} hint={hint}>
      <Radio.Group
        aria-label={label}
        optionType="button"
        value={value}
        options={options.map((option) => ({ value: option.value, label: option.label }))}
        onChange={(event) => onChange(event.target.value as T)}
      />
    </LariFormField>
  );
}

/** Where the display settings are kept, from the synchronisation status of the account (spec 5.2). */
export function storageDescription(status: PreferencesSyncStatus): string {
  switch (status) {
    case 'synced':
    case 'syncing':
      return 'Display settings are saved to your account and follow you to other browsers.';
    case 'unavailable':
      return 'Not available on this host: display settings are saved in this browser only.';
    case 'error':
      return 'Could not reach the server: display settings are saved in this browser for now.';
    default:
      return 'Display settings are saved in this browser and apply to every account that uses it.';
  }
}

const browserTimeZone = () => {
  try {
    return Intl.DateTimeFormat().resolvedOptions().timeZone;
  } catch {
    return 'UTC';
  }
};

export function PreferencesPage() {
  const [preferences, update] = useUserPreferences();
  const { preference: themePreference, setPreference: setThemePreference } = useLariTheme();
  const syncStatus = usePreferencesSyncStatus();
  const atDefaults = themePreference === 'system' && JSON.stringify(preferences) === JSON.stringify(DEFAULT_PREFERENCES);
  const set = <K extends keyof UserPreferences>(key: K) => (value: UserPreferences[K]) => update({ [key]: value } as Partial<UserPreferences>);

  return (
    <div className="preferences-page">
      <LariPageHeader
        title="Preferences"
        subtitle={syncStatus === 'synced' || syncStatus === 'syncing'
          ? 'How the console looks and behaves for you. Display settings follow your account.'
          : 'How the console looks and behaves for you. Display settings are saved in this browser.'}
      />

      <ProfileSection />
      <PasswordSection />

      <LariAdminCard title="Appearance" description="Applied at once; nothing to save.">
        <div className="preferences-page__form">
          <Choice<LariThemePreference>
            label="Theme"
            hint="System follows your operating system, including when it switches at night."
            value={themePreference}
            onChange={setThemePreference}
            options={[
              { value: 'system', label: 'System' },
              { value: 'light', label: 'Light' },
              { value: 'dark', label: 'Dark' },
            ]}
          />
          <Choice
            label="Screen density"
            hint="The height of buttons, fields and table rows."
            value={preferences.density}
            onChange={set('density')}
            options={[
              { value: 'compact', label: 'Compact' },
              { value: 'default', label: 'Default' },
              { value: 'comfortable', label: 'Comfortable' },
            ]}
          />
          <Choice
            label="Message text size"
            hint="The size of messages and code in the chat."
            value={preferences.messageTextSize}
            onChange={set('messageTextSize')}
            options={[
              { value: 'small', label: 'Small' },
              { value: 'default', label: 'Default' },
              { value: 'large', label: 'Large' },
            ]}
          />
          <Choice
            label="Motion"
            hint="Reduce turns animations and smooth scrolling off; keep motion ignores the operating system setting."
            value={preferences.motion}
            onChange={set('motion')}
            options={[
              { value: 'system', label: 'Follow system' },
              { value: 'on', label: 'Reduce motion' },
              { value: 'off', label: 'Keep motion' },
            ]}
          />
        </div>
      </LariAdminCard>

      <LariAdminCard title="Chat" description="How the conversation screen works for you.">
        <div className="preferences-page__form">
          <Choice
            label="Agent work"
            hint="Debug shows reasoning, tool calls and results as separate cards."
            value={preferences.chatDisplayMode}
            onChange={set('chatDisplayMode')}
            options={[
              { value: 'default', label: 'Default' },
              { value: 'debug', label: 'Debug' },
            ]}
          />
          <Choice
            label="Send a message with"
            hint="The message box tells you which keys send."
            value={preferences.sendMode}
            onChange={set('sendMode')}
            options={[
              { value: 'enter', label: 'Enter' },
              { value: 'modifier', label: 'Ctrl or Cmd + Enter' },
            ]}
          />
        </div>
      </LariAdminCard>

      <LariAdminCard title="Regional format" description="Dates, numbers and time zone. The interface language is English; this changes how values are written, not the words. Currency stays the tenant's.">
        <div className="preferences-page__form">
          <LariFormField label="Format">
            <Select
              aria-label="Regional format"
              value={preferences.locale}
              onChange={(value) => update({ locale: value })}
              options={[
                { value: 'tenant', label: 'Use the tenant setting' },
                ...REGIONAL_LOCALES.map((entry) => ({ value: entry.value, label: entry.label })),
              ]}
            />
          </LariFormField>
          <LariFormField label="Time zone">
            <Select
              aria-label="Time zone"
              value={preferences.timeZone}
              onChange={(value) => update({ timeZone: value })}
              options={[
                { value: 'tenant', label: 'Use the tenant setting' },
                { value: 'browser', label: `This browser (${browserTimeZone()})` },
              ]}
            />
          </LariFormField>
        </div>
      </LariAdminCard>

      <LariFormFooter
        className="preferences-page__footer"
        start={<span className="preferences-page__storage" role="status">{storageDescription(syncStatus)}</span>}
        blockedReason={atDefaults ? 'Display settings are already at their defaults.' : undefined}
      >
        <Button
          onClick={() => { resetPreferences(); setThemePreference('system'); }}
          disabled={atDefaults}
        >
          Reset display settings
        </Button>
      </LariFormFooter>
    </div>
  );
}

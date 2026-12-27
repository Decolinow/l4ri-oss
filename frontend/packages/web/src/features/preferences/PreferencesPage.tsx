import React, { useEffect, useState } from 'react';
import { Alert, Button, Input, Popconfirm, Select } from 'antd';
import { LariChoice } from '../../design-system/components/LariChoice';
import './preferences.css';
import { useMediaQuery } from '../../hooks/useMediaQuery';
import { consoleNoticeOn, registeredConsoleNotices } from '../../app/preferences/consoleNotices';
import { NoticePreferencesSection } from './NoticePreferencesSection';
import { useAuth } from '../../app/AuthContext';
import {
  DEFAULT_PREFERENCES,
  LANGUAGES,
  REGIONAL_LOCALES,
  resetPreferences,
  useUserPreferences,
  type UserPreferences,
} from '../../app/preferences/userPreferences';
import { usePreferencesSyncStatus, type PreferencesSyncStatus } from '../../app/preferences/serverPreferences';
import { LariAdminCard } from '../../design-system/components/LariAdminCard';
import { LariFormField, LariFormFooter, describeMissingFields } from '../../design-system/components/LariForm';
import { LariPageHeader } from '../../design-system/layouts/LariPageHeader';
import { msg, t } from '../../i18n';
import { McpConnectionsSection } from './McpConnectionsSection';
import { MyMemoriesCard } from './MyMemoriesCard';
import { SignedInDevicesList } from './SignedInDevicesList';
import { AccessTokensCard } from './AccessTokensCard';
import { VoicePreferencesSection } from '../chat/voice/VoicePreferencesSection';
import { WhatsAppLinkCard } from './WhatsAppLinkCard';
import { zoneName } from './zoneName';
import { TwoFactorSection } from '../account-security/TwoFactorSection';
import { useLariTheme, type LariThemePreference } from '../../design-system/theme';
import type { AuthenticationResult } from '../../types';

/** The same minimum as registration. */
export const PASSWORD_MIN_LENGTH = 10;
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
      message={t('Not available on this server')}
      description={t('This server does not offer {what}. Ask an administrator to change it for you.', { what })}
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
        setOutcome({ tone: 'error', text: problem.message || t('Could not save your name. Try again.') });
      } else {
        await refreshProfile().catch(() => undefined);
        setOutcome({ tone: 'success', text: t('Your name was saved.') });
      }
    } catch {
      setOutcome({ tone: 'error', text: t('Could not reach the server. Try again.') });
    } finally {
      setSaving(false);
    }
  };

  return (
    <LariAdminCard title={t('Profile')} description={t('How your name appears to you and in the audit trail. Your e-mail, user name and access are managed by an administrator.')}>
      {unavailable ? <UnavailableNotice what={t('changing the display name')} /> : (
        <form className="preferences-page__form" onSubmit={save} noValidate>
          <LariFormField
            label={t('Display name')}
            required
            hint={t('Up to {max} characters.', { max: DISPLAY_NAME_MAX_LENGTH })}
            error={trimmed.length > DISPLAY_NAME_MAX_LENGTH ? t('Use at most {max} characters.', { max: DISPLAY_NAME_MAX_LENGTH }) : undefined}
          >
            <Input value={name} onChange={(event) => setName(event.target.value)} autoComplete="name" maxLength={DISPLAY_NAME_MAX_LENGTH + 20} />
          </LariFormField>
          <Notice outcome={outcome} />
          <LariFormFooter
            blockedReason={trimmed.length === 0
              ? describeMissingFields([t('Display name')])
              : trimmed.length > DISPLAY_NAME_MAX_LENGTH
                ? t('Use at most {max} characters.', { max: DISPLAY_NAME_MAX_LENGTH })
                : unchanged ? t('No changes to save.') : undefined}
          >
            <Button type="primary" htmlType="submit" loading={saving} disabled={invalid || unchanged}>{t('Save name')}</Button>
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
  // Closed until asked for: three password fields would otherwise be the biggest thing on a page about preferences.
  const [open, setOpen] = useState(false);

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
        setOutcome({ tone: 'success', text: t('Your password was changed. Your other sessions were signed out.') });
        setCurrentPassword('');
        setNewPassword('');
        setConfirmation('');
      } else if (response.status === 429) {
        setOutcome({ tone: 'error', text: t('Too many attempts. Wait a moment and try again.') });
      } else {
        const problem = await readProblem(response);
        if (problem.code === 'no_local_password') setNoLocalPassword(true);
        else if (problem.code === 'invalid_current_password' || response.status === 403) {
          setCurrentError(problem.message || t('The current password is not correct.'));
        } else if (response.status === 400) {
          setNewError(problem.message || t('The new password does not meet the policy.'));
        } else {
          setOutcome({ tone: 'error', text: problem.message || t('Could not change the password. Try again.') });
        }
      }
    } catch {
      setOutcome({ tone: 'error', text: t('Could not reach the server. Try again.') });
    } finally {
      setSaving(false);
    }
  };

  return (
    <LariAdminCard
      title={t('Password')}
      description={t('Use at least {min} characters, different from your current password. Changing it signs you out of your other browsers and devices.', { min: PASSWORD_MIN_LENGTH })}
    >
      {!open ? (
        <Button aria-expanded={false} onClick={() => setOpen(true)}>{t('Change password')}</Button>
      ) : unavailable ? <UnavailableNotice what={t('changing the password')} /> : noLocalPassword ? (
        <Alert type="info" showIcon className="preferences-page__notice" message={t('This account signs in with an external provider and has no local password.')} />
      ) : (
        <form className="preferences-page__form" onSubmit={submit} noValidate>
          <LariFormField label={t('Current password')} required error={currentError}>
            <Input.Password value={currentPassword} onChange={(event) => setCurrentPassword(event.target.value)} autoComplete="current-password" />
          </LariFormField>
          <LariFormField
            label={t('New password')}
            required
            hint={t('At least {min} characters.', { min: PASSWORD_MIN_LENGTH })}
            error={newError ?? (tooShort ? t('Use at least {min} characters.', { min: PASSWORD_MIN_LENGTH }) : sameAsCurrent ? t('The new password must be different from the current one.') : undefined)}
          >
            <Input.Password value={newPassword} onChange={(event) => setNewPassword(event.target.value)} autoComplete="new-password" />
          </LariFormField>
          <LariFormField label={t('Confirm new password')} required error={mismatch ? t('The passwords do not match.') : undefined}>
            <Input.Password value={confirmation} onChange={(event) => setConfirmation(event.target.value)} autoComplete="new-password" />
          </LariFormField>
          <Notice outcome={outcome} />
          <LariFormFooter
            blockedReason={ready ? undefined : describeMissingFields([
              currentPassword.length === 0 && t('Current password'),
              newPassword.length === 0 && t('New password'),
              newPassword.length > 0 && confirmation.length === 0 && t('Confirm new password'),
            ]) ?? (tooShort || sameAsCurrent || mismatch ? t('Fix the highlighted fields to continue.') : undefined)}
          >
            <Button type="primary" htmlType="submit" loading={saving} disabled={!ready}>{t('Change password')}</Button>
          </LariFormFooter>
        </form>
      )}
    </LariAdminCard>
  );
}

function DevicesSection() {
  const { logoutAll } = useAuth();
  const [busy, setBusy] = useState(false);
  const [outcome, setOutcome] = useState<Outcome>(null);

  const signOutEverywhere = async () => {
    setBusy(true);
    setOutcome(null);
    try {
      await logoutAll();
    } catch {
      setOutcome({ tone: 'error', text: t('Could not sign out of all devices. Try again.') });
      setBusy(false);
    }
  };

  return (
    <LariAdminCard title={t('Where you are signed in')} description={t('Where your account is signed in to this organization. Signing out of all of them includes this one.')}>
      <SignedInDevicesList />
      <Popconfirm title={t('Sign out everywhere now?')} okText={t('Sign out')} cancelText={t('Cancel')} onConfirm={() => void signOutEverywhere()}>
        <Button danger loading={busy}>{t('Sign out of all devices')}</Button>
      </Popconfirm>
      <Notice outcome={outcome} />
    </LariAdminCard>
  );
}

const GROUPS = {
  display: msg('Display'),
  region: msg('Language and region'),
  chat: msg('Chat and voice'),
  notices: msg('Notices'),
  memory: msg('Memory'),
  account: msg('Account and security'),
} as const;

type GroupKey = keyof typeof GROUPS;

const GROUP_KEYS = Object.keys(GROUPS) as GroupKey[];

/** The section an address points at: its own anchor, or the authenticator, which lives under the account. */
const sectionFromHash = (hash: string): GroupKey | null => {
  if (hash === '#two-factor') return 'account';
  return GROUP_KEYS.find((name) => hash === `#preferences-${name}`) ?? null;
};

function Group({ name, children }: { name: GroupKey; children: React.ReactNode }) {
  const id = `preferences-${name}`;
  return (
    <section className="preferences-page__group" id={id} tabIndex={-1} aria-labelledby={`${id}-title`}>
      <h2 className="preferences-page__group-title" id={`${id}-title`}>{t(GROUPS[name])}</h2>
      {children}
    </section>
  );
}

const showGroup = (name: GroupKey) => {
  window.history.replaceState(window.history.state, '', `#preferences-${name}`);
  const section = document.getElementById(`preferences-${name}`);
  section?.scrollIntoView?.({ block: 'start' });
  section?.focus({ preventScroll: true });
};

/** The section open on a phone, kept in the address so Back and a shared link work. */
function useOpenSection(): [GroupKey | null, (name: GroupKey | null) => void] {
  const [open, setOpen] = useState<GroupKey | null>(() => sectionFromHash(window.location.hash));
  useEffect(() => {
    const follow = () => setOpen(sectionFromHash(window.location.hash));
    window.addEventListener('hashchange', follow);
    window.addEventListener('popstate', follow);
    return () => {
      window.removeEventListener('hashchange', follow);
      window.removeEventListener('popstate', follow);
    };
  }, []);
  const go = (name: GroupKey | null) => {
    const address = `${window.location.pathname}${window.location.search}${name ? `#preferences-${name}` : ''}`;
    window.history.pushState(window.history.state, '', address);
    setOpen(name);
  };
  return [open, go];
}

/** Where the display settings are kept, from the synchronisation status of the account (spec 5.2). */
export function storageDescription(status: PreferencesSyncStatus): string {
  switch (status) {
    case 'synced':
    case 'syncing':
      return t('Display settings are saved to your account and follow you to other browsers.');
    case 'unavailable':
      return t('Not available on this server: display settings are saved in this browser only.');
    case 'error':
      return t('Could not reach the server: display settings are saved in this browser for now.');
    default:
      return t('Display settings are saved in this browser and apply to every account that uses it.');
  }
}

const browserTimeZone = () => {
  try {
    return Intl.DateTimeFormat().resolvedOptions().timeZone;
  } catch {
    return 'UTC';
  }
};

/** A time zone as people call it ("Brasilia Standard Time"); the zone id when the browser cannot name it. */
export function PreferencesPage() {
  const { profile, apiFetch } = useAuth();
  const workspaceZone = profile?.timeZone;
  const [preferences, update] = useUserPreferences();
  const { preference: themePreference, setPreference: setThemePreference } = useLariTheme();
  const syncStatus = usePreferencesSyncStatus();
  // The language and the notice choices are not display settings: a reset keeps them.
  const kept = {
    language: preferences.language,
    consoleNoticeApprovals: preferences.consoleNoticeApprovals,
    consoleNoticeFailures: preferences.consoleNoticeFailures,
    consoleNoticeVideoReady: preferences.consoleNoticeVideoReady,
  };
  const atDefaults = themePreference === 'system'
    && JSON.stringify({ ...preferences, ...kept }) === JSON.stringify({ ...DEFAULT_PREFERENCES, ...kept });
  const phone = useMediaQuery('(max-width: 768px)');
  const [open, go] = useOpenSection();
  const notices = registeredConsoleNotices();
  const set = <K extends keyof UserPreferences>(key: K) => (value: UserPreferences[K]) => update({ [key]: value } as Partial<UserPreferences>);

  const sections: Record<GroupKey, React.ReactNode> = {
    display: (
      <>
      <LariAdminCard
        title={t('Appearance')}
        description={t('Applied at once; nothing to save.')}
        actions={(
          <Button
            onClick={() => { resetPreferences(); update(kept); setThemePreference('system'); }}
            disabled={atDefaults}
            title={atDefaults ? t('Display settings are already at their defaults.') : undefined}
          >
            {t('Reset display settings')}
          </Button>
        )}
      >
        <div className="preferences-page__form">
          <LariChoice<LariThemePreference>
            label={t('Theme')}
            hint={t('System follows your operating system, including when it switches at night.')}
            value={themePreference}
            onChange={setThemePreference}
            options={[
              { value: 'system', label: t('System') },
              { value: 'light', label: t('Light') },
              { value: 'dark', label: t('Dark') },
            ]}
          />
          <LariChoice
            label={t('Screen density')}
            hint={t('The height of buttons, fields and table rows.')}
            value={preferences.density}
            onChange={set('density')}
            options={[
              { value: 'compact', label: t('Compact') },
              { value: 'default', label: t('Default') },
              { value: 'comfortable', label: t('Comfortable') },
            ]}
          />
          <LariChoice
            label={t('Message text size')}
            hint={t('The size of messages and code in the chat.')}
            value={preferences.messageTextSize}
            onChange={set('messageTextSize')}
            options={[
              { value: 'small', label: t('Small') },
              { value: 'default', label: t('Default') },
              { value: 'large', label: t('Large') },
            ]}
          />
          <LariChoice
            label={t('Motion')}
            hint={t('Reduce turns animations and smooth scrolling off; keep motion ignores the operating system setting.')}
            value={preferences.motion}
            onChange={set('motion')}
            options={[
              { value: 'system', label: t('Follow system') },
              { value: 'on', label: t('Reduce motion') },
              { value: 'off', label: t('Keep motion') },
            ]}
          />
        </div>
        <p className="preferences-page__storage" role="status">{storageDescription(syncStatus)}</p>
      </LariAdminCard>
      </>
    ),
    region: (
      <>
      <LariAdminCard title={t('Language')} description={t('The language of the screens and of the messages the system writes for you.')}>
        <div className="preferences-page__form">
          <LariFormField label={t('Language')}>
            <Select
              aria-label={t('Language')}
              value={preferences.language}
              onChange={(value) => update({ language: value })}
              options={LANGUAGES.map((entry) => ({ value: entry.value, label: entry.label }))}
            />
          </LariFormField>
        </div>
      </LariAdminCard>

      <LariAdminCard title={t('Date and time')} description={t('Dates follow this language everywhere. Numbers on the Administration screens follow the interface language, and the currency is the one of the workspace.')}>
        <div className="preferences-page__form">
          <LariFormField label={t('Format')}>
            <Select
              aria-label={t('Regional format')}
              value={preferences.locale}
              onChange={(value) => update({ locale: value })}
              options={[
                { value: 'tenant', label: t('Automatic (follows your language)') },
                ...REGIONAL_LOCALES.map((entry) => ({ value: entry.value, label: entry.label })),
              ]}
            />
          </LariFormField>
          <LariFormField label={t('Time zone')}>
            <Select
              aria-label={t('Time zone')}
              value={preferences.timeZone}
              onChange={(value) => update({ timeZone: value })}
              options={[
                { value: 'tenant', label: workspaceZone ? t('{value} (workspace default)', { value: zoneName(workspaceZone) }) : t('Workspace default') },
                { value: 'browser', label: t('This browser ({zone})', { zone: zoneName(browserTimeZone()) }) },
              ]}
            />
          </LariFormField>
        </div>
      </LariAdminCard>
      </>
    ),
    chat: (
      <>
      <LariAdminCard title={t('Chat')} description={t('How the conversation screen works for you.')}>
        <div className="preferences-page__form">
          <LariChoice
            label={t("Show the assistant's steps")}
            hint={t('Everything shows reasoning, tool calls and results as separate cards.')}
            value={preferences.chatDisplayMode}
            onChange={set('chatDisplayMode')}
            options={[
              { value: 'default', label: t('Summary') },
              { value: 'debug', label: t('Everything') },
            ]}
          />
          <LariChoice
            label={t('Send a message with')}
            hint={t('The message box tells you which keys send.')}
            value={preferences.sendMode}
            onChange={set('sendMode')}
            options={[
              { value: 'enter', label: t('Enter') },
              { value: 'modifier', label: t('Ctrl or Cmd + Enter') },
            ]}
          />
        </div>
      </LariAdminCard>

      <VoicePreferencesSection apiFetch={apiFetch} />
      </>
    ),
    notices: (
      <>
      <NoticePreferencesSection />
      </>
    ),
    memory: (
      <>
      <MyMemoriesCard apiFetch={apiFetch} />
      </>
    ),
    account: (
      <>
      <ProfileSection />
      <PasswordSection />
      <div id="two-factor" tabIndex={-1}>
        <TwoFactorSection />
      </div>
      <DevicesSection />
      <WhatsAppLinkCard />
      <McpConnectionsSection />
      <AccessTokensCard />
      </>
    ),
  };

  // What a section holds now, so a phone user need not open it to know.
  const current: Partial<Record<GroupKey, string>> = {
    display: { system: t('System'), light: t('Light'), dark: t('Dark') }[themePreference],
    region: LANGUAGES.find((entry) => entry.value === preferences.language)?.label,
    notices: notices.length > 0
      ? t('{count} on', { count: notices.filter((kind) => consoleNoticeOn(preferences, kind)).length })
      : undefined,
  };

  if (phone && open) {
    return (
      <div className="preferences-page">
        <Button type="link" className="preferences-page__back" onClick={() => go(null)}>← {t('Preferences')}</Button>
        <Group name={open}>{sections[open]}</Group>
      </div>
    );
  }

  return (
    <div className="preferences-page">
      <LariPageHeader
        title={t('Preferences')}
        subtitle={syncStatus === 'synced' || syncStatus === 'syncing'
          ? t('How the console looks and behaves for you. Display settings follow your account.')
          : t('How the console looks and behaves for you. Display settings are saved in this browser.')}
      />

      {phone ? (
        <nav className="preferences-page__list" aria-label={t('Preference sections')}>
          {GROUP_KEYS.map((name) => (
            <button type="button" key={name} className="preferences-page__list-item" onClick={() => go(name)}>
              <span>{t(GROUPS[name])}</span>
              <span className="preferences-page__list-value">{current[name]}</span>
              <span aria-hidden>›</span>
            </button>
          ))}
        </nav>
      ) : (
        <div className="preferences-page__layout">
          <nav className="preferences-page__index" aria-label={t('Preference sections')}>
            {GROUP_KEYS.map((name) => (
              <Button key={name} type="text" onClick={() => showGroup(name)}>{t(GROUPS[name])}</Button>
            ))}
          </nav>
          <div className="preferences-page__content">
            {GROUP_KEYS.map((name) => <Group key={name} name={name}>{sections[name]}</Group>)}
          </div>
        </div>
      )}
    </div>
  );
}

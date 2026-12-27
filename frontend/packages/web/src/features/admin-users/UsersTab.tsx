import React, { useMemo, useRef, useState } from 'react';
import {
  LariFormField as FormField,
  LariFormFooter as FormFooter,
  LariFormToggleField,
} from '../../design-system/components/LariForm';
import { useAuth } from '../../app/AuthContext';
import { useApiRequest } from '../../hooks/useApiRequest';
import { ApiRequestError } from '../../services/http/apiError';
import { AccessProfile, AccessProfileRef, UserAccessProfile } from '../../types';
import {
  Alert,
  Button,
  Checkbox,
  Flex,
  Input,
  Tag,
  Typography,
} from 'antd';
import { LariModal } from '../../design-system/components/LariModal';
import { LariDataTable } from '../../design-system/components/LariDataTable';
import { LariStatusTag } from '../../design-system/components/LariStatusTag';
import { normalizeProfileRefs } from '../admin-access-profiles/accessCatalog';
import { AccessProfileSelect } from '../admin-access-profiles/AccessProfileSelect';
import { EffectivePermissions } from '../admin-access-profiles/EffectivePermissions';
import { lastRestrictedHolderText } from '../admin-access-profiles/accessProfilesApi';
import { useAccessCatalog } from '../admin-access-profiles/useAccessCatalog';
import { useAccessProfiles } from '../admin-access-profiles/useAccessProfiles';
import { PERMISSIONS } from '../admin/adminPermissions';
import { DeleteOutlined, EditOutlined, FileOutlined, KeyOutlined, SaveOutlined, SearchOutlined, UserAddOutlined } from '@ant-design/icons';
import { buildResetLink } from '../../services/passwordRecovery';
import { useAdminFormatters } from '../../hooks/useFormatters';
import { NewUserDialog, type CreatedUser } from './NewUserDialog';
import { MANAGE_ALL_MEDIA, UserFilesDialog } from './UserFilesDialog';
import { t } from '../../i18n';
import { useTestRows } from '../admin/useTestRows';

const HOST_LEVEL = new Set<string>([PERMISSIONS.tenantsManage, PERMISSIONS.platformView]);

/** The profiles a user holds, with names: the answer's `profiles`, or the bare ids when an older answer has none. */
function profilesOf(user: UserAccessProfile): AccessProfileRef[] {
  const named = normalizeProfileRefs(user.profiles);
  if (named.length > 0) return named;
  return normalizeProfileRefs(user.profileIds);
}

/**
 * The refusals of a user change that name something the person can fix: the last holder of a grant-restricted permission (the API
 * says which permission in its message, between single quotes) and the last administrator. Anything else is the API's own text.
 */
export function describeUserSaveError(error: unknown, labelFor: (id: string) => string): { title?: string; text: string } {
  if (!(error instanceof ApiRequestError)) {
    return { text: error instanceof Error ? error.message : t('Failed to save.') };
  }
  if (error.code === 'last_restricted_holder') {
    const id = /'([^']+)'/.exec(error.message)?.[1];
    return {
      title: t('This change would leave a restricted permission without a holder'),
      text: id ? t('{reason} Assign it to another user first.', { reason: lastRestrictedHolderText(labelFor(id)) }) : error.message,
    };
  }
  if (error.code === 'last_administrator') {
    return { title: t('An organization must keep an administrator'), text: error.message };
  }
  return { text: error.message || t('Failed to save.') };
}

interface UserDraft {
  isActive: boolean;
  profileIds: string[];
}

export function UsersTab({
  users,
  onUsersChange,
  currentUserId,
  onNotice,
  onError,
  listLoading = false,
}: {
  users: UserAccessProfile[];
  onUsersChange: (users: UserAccessProfile[]) => void;
  currentUserId?: string;
  onNotice: (message: string) => void;
  onError: (message: string | null) => void;
  /** The list is still on its way: the table shows placeholder rows instead of saying it is empty. */
  listLoading?: boolean;
}) {
  const requestJson = useApiRequest();
  // Granted only by name: the server reads the claim, and no role stands in for it.
  const mayManageFiles = useAuth().profile?.permissions?.includes(MANAGE_ALL_MEDIA) === true;
  const [filesOf, setFilesOf] = useState<UserAccessProfile | null>(null);
  const accessProfiles = useAccessProfiles();
  const catalog = useAccessCatalog();
  const { formatDate } = useAdminFormatters();
  const [isSaving, setIsSaving] = useState(false);
  const [editingUserId, setEditingUserId] = useState<string | null>(null);
  const [draft, setDraft] = useState<UserDraft | null>(null);
  // A refusal of the save, shown inside the dialog that is still open so it is not hidden behind it.
  const [saveError, setSaveError] = useState<{ title?: string; text: string } | null>(null);
  const [query, setQuery] = useState('');
  // The single-use link of the last reset, shown once for the administrator to hand over.
  const [resetLink, setResetLink] = useState<{ name: string; userId: string; url: string; expiresAt: string; isNew?: boolean; emailTo?: string } | null>(null);
  const [creating, setCreating] = useState(false);
  const [incompleteCreation, setIncompleteCreation] = useState<{ name: string; failed: string[] } | null>(null);
  // The user being deleted, with the choice about their data (off unless ticked) and the refusal to show in the dialog.
  const [deletion, setDeletion] = useState<{ user: UserAccessProfile; eraseData: boolean; busy: boolean; error?: string } | null>(null);
  const editingUser = users.find((user) => user.userId === editingUserId) || null;
  const filteredUsers = useMemo(() => {
    const needle = query.trim().toLowerCase();
    if (!needle) return users;
    return users.filter((user) => `${user.displayName} ${user.userName} ${user.email}`.toLowerCase().includes(needle));
  }, [query, users]);

  const sortedUsers = useMemo(() => [...filteredUsers].sort((a, b) => a.displayName.localeCompare(b.displayName)), [filteredUsers]);
  const userRows = useTestRows(sortedUsers, (user) => [user.displayName, user.userName]);

  // The dialog is mounted only while a user is edited, so the browser cannot return the focus to the row action by itself.
  const openerRef = useRef<HTMLElement | null>(null);

  const startEditing = (user: UserAccessProfile) => {
    openerRef.current = document.activeElement instanceof HTMLElement ? document.activeElement : null;
    onError(null);
    setSaveError(null);
    setDraft({ isActive: user.isActive, profileIds: [...(user.profileIds ?? profilesOf(user).map((profile) => profile.id))] });
    setEditingUserId(user.userId);
  };

  const closeEditor = () => {
    setEditingUserId(null);
    setDraft(null);
    const opener = openerRef.current;
    openerRef.current = null;
    if (opener) window.setTimeout(() => { if (opener.isConnected) opener.focus(); }, 0);
  };

  // The effective permissions this choice would give: the union of the chosen profiles, plus the host-level grants the user
  // already has (a profile never carries those). The server computes the real value when it saves.
  const effectivePermissions = useMemo(() => {
    if (!editingUser || !draft) return [];
    const byId = new Map<string, AccessProfile>(accessProfiles.profiles.map((profile) => [profile.id, profile]));
    const union = new Set<string>();
    for (const id of draft.profileIds) byId.get(id)?.permissions.forEach((permission) => union.add(permission));
    editingUser.permissions.filter((permission) => HOST_LEVEL.has(permission.toLowerCase())).forEach((permission) => union.add(permission));
    return Array.from(union);
  }, [accessProfiles.profiles, draft, editingUser]);

  const saveUser = async (user: UserAccessProfile, values: UserDraft) => {
    setIsSaving(true);
    onError(null);
    setSaveError(null);
    try {
      const updated = await requestJson(`/api/admin/users/${user.userId}`, {
        method: 'PUT',
        headers: { 'Content-Type': 'application/json' },
        // The type is closed: roles and permissions are effective values and are never sent.
        body: JSON.stringify({ isActive: values.isActive, profileIds: values.profileIds }),
      });
      onUsersChange(users.map((candidate) =>
        candidate.userId === updated.userId ? updated : candidate));
      closeEditor();
      // Profile counts changed: the list of the Access profiles screen reads them again when it opens.
      onNotice(t("{name}'s access updated.", { name: updated.displayName }));
    } catch (error) {
      setSaveError(describeUserSaveError(error, catalog.labelFor));
    } finally {
      setIsSaving(false);
    }
  };

  const createResetLink = async (user: UserAccessProfile) => {
    onError(null);
    try {
      const ticket = await requestJson(`/api/admin/users/${user.userId}/password-reset`, { method: 'POST' }) as NonNullable<CreatedUser['ticket']>;
      setResetLink({
        name: user.displayName,
        userId: user.userId,
        url: buildResetLink(window.location.origin, user.tenantId, ticket.token),
        expiresAt: ticket.expiresAt,
        emailTo: ticket.emailAvailable ? user.email : undefined,
      });
    } catch (error) {
      onError(error instanceof Error ? error.message : t('Could not create the reset link.'));
    }
  };

  const emailLink = async (link: { userId: string; emailTo?: string }) => {
    onError(null);
    try {
      await requestJson(`/api/admin/users/${link.userId}/password-reset/email`, { method: 'POST' });
      setResetLink(null);
      onNotice(t('A password link was sent to {email}.', { email: link.emailTo ?? '' }));
    } catch (error) {
      onError(error instanceof Error ? error.message : t('Could not send the e-mail. Copy the link instead.'));
    }
  };

  const deleteUser = async (user: UserAccessProfile, eraseData: boolean) => {
    onError(null);
    setDeletion({ user, eraseData, busy: true });
    try {
      await requestJson(`/api/admin/users/${user.userId}${eraseData ? '?eraseData=true' : ''}`, { method: 'DELETE' });
      setDeletion(null);
      onUsersChange(users.filter((candidate) => candidate.userId !== user.userId));
      onNotice(t('{name} was deleted.', { name: user.displayName }));
    } catch (error) {
      setDeletion({ user, eraseData, busy: false, error: error instanceof Error ? error.message : t('Could not delete the user.') });
    }
  };

  const added = async ({ user, ticket, failed }: CreatedUser) => {
    setCreating(false);
    setIncompleteCreation(failed.length > 0 ? { name: user.displayName, failed } : null);
    if (ticket) {
      setResetLink({
        name: user.displayName,
        userId: user.userId,
        url: buildResetLink(window.location.origin, user.tenantId, ticket.token),
        expiresAt: ticket.expiresAt,
        emailTo: ticket.emailAvailable ? user.email : undefined,
        isNew: true,
      });
    } else {
      onError(t('{name} was created, but the link could not be made. Use "Reset password" on the row.', { name: user.displayName }));
    }
    onNotice(t('{name} was created.', { name: user.displayName }));
    try {
      onUsersChange(await requestJson('/api/admin/users') as UserAccessProfile[]);
    } catch {
      onUsersChange([...users, user]);
    }
  };

  return (
    <Flex vertical gap="middle" className="users-tab">
      <Flex justify="flex-end">
        <Button type="primary" icon={<UserAddOutlined aria-hidden />} onClick={() => setCreating(true)}>{t('New user')}</Button>
      </Flex>
      <Input type="search" prefix={<SearchOutlined aria-hidden />} value={query} onChange={(event) => setQuery(event.target.value)} placeholder={t('Search users…')} aria-label={t('Search users')} allowClear className="lari-u-width-100-percent lari-u-max-width-420px" />
      {incompleteCreation && (
        <Alert
          type="warning"
          showIcon
          closable
          role="alert"
          onClose={() => setIncompleteCreation(null)}
          title={t('{name} was created, but not everything was saved', { name: incompleteCreation.name })}
          description={<ul>{incompleteCreation.failed.map((line) => <li key={line}>{line}</li>)}</ul>}
        />
      )}
      {userRows.testSwitch}
      <LariDataTable<UserAccessProfile>
        density="compact"
        layout="rows"
        items={userRows.visible}
        loading={listLoading}
        getKey={(user) => user.userId}
        itemNoun={t('users')}
        aria-label={t('Users')}
        getRowLabel={(user) => user.displayName}
        emptyState={<Typography.Text type="secondary">{query ? t('No users match “{query}”. Try part of the name or email.', { query }) : t('No users to show. Create one with “New user”, or people appear here when they first sign in.')}</Typography.Text>}
        rowTitle={(user) => ({
          text: user.displayName,
          subtitle: user.isServiceAccount
            ? <Flex gap={8} align="center" wrap><span>{`@${user.userName} · ${user.email}`}</span><Tag>{t('Service account')}</Tag></Flex>
            : `@${user.userName} · ${user.email}`,
        })}
        // The list opens on the people who can sign in; an inactive account is one press of "Inactive" away.
        chipFilter={{
          label: t('Status'),
          get: (user) => (user.isActive ? 'active' : 'inactive'),
          options: [{ value: 'active', label: t('Active') }, { value: 'inactive', label: t('Inactive') }],
        }}
        defaultChip="active"
        // A row opens its editor, as the Edit action does; a service account is not edited by a person here.
        onSelect={(user) => { if (!user.isServiceAccount) startEditing(user); }}
        // A service account is not edited by a person here: no Edit action.
        rowActions={(user) => (user.isServiceAccount ? [] : [
          { key: 'edit', label: t('Edit'), icon: <EditOutlined aria-hidden />, primary: true, onClick: () => startEditing(user) },
          ...(user.isActive ? [{
            key: 'reset-password',
            label: t('Reset password'),
            icon: <KeyOutlined aria-hidden />,
            danger: false,
            confirm: {
              title: t('Reset the password of {name}?', { name: user.displayName }),
              description: t('You get a single-use link to hand over. The current password keeps working until the link is used.'),
              okText: t('Create reset link'),
            },
            onClick: () => createResetLink(user),
          }] : []),
          ...(mayManageFiles ? [{
            key: 'files',
            label: t('Files'),
            icon: <FileOutlined aria-hidden />,
            onClick: () => setFilesOf(user),
          }] : []),
          // Only a deactivated account is deleted, and never your own.
          ...(!user.isActive && user.userId !== currentUserId ? [{
            key: 'delete',
            label: t('Delete user'),
            icon: <DeleteOutlined aria-hidden />,
            danger: true,
            onClick: () => setDeletion({ user, eraseData: false, busy: false }),
          }] : []),
        ])}
        columns={[
          { header: t('User'), key: 'user', role: 'title', sortValue: (user) => user.displayName.toLowerCase(), render: (user) => user.displayName },
          {
            header: t('Access profiles'),
            key: 'profiles',
            role: 'meta',
            sortValue: (user) => profilesOf(user).map((profile) => profile.name).join(',').toLowerCase(),
            render: (user) => {
              const held = profilesOf(user);
              return held.length > 0
                ? <Flex gap={4} wrap>{held.map((profile) => <Tag key={profile.id}>{t(profile.name)}</Tag>)}</Flex>
                : '—';
            },
          },
          {
            header: t('Status'),
            key: 'status',
            kind: 'status',
            sortValue: (user) => Number(user.isActive),
            render: (user) => <LariStatusTag status={user.isActive ? 'Active' : 'Inactive'} labels={{ Active: t('Active'), Inactive: t('Inactive') }} />,
          },
        ]}
      />

      {resetLink && (
        <LariModal title={resetLink.isNew ? t('Set password link for {name}', { name: resetLink.name }) : t('Password reset for {name}', { name: resetLink.name })} onClose={() => setResetLink(null)}>
          <Flex vertical gap="middle">
            <Typography.Paragraph>
              {t('Send this link to the person. It works once and expires {date}. It is not shown again.', { date: formatDate(resetLink.expiresAt) })}
            </Typography.Paragraph>
            <Input readOnly aria-label={resetLink.isNew ? t('Set password link') : t('Password reset link')} value={resetLink.url} onFocus={(event) => event.target.select()} />
            <Typography.Text copyable={{ text: resetLink.url }}>{t('Copy link')}</Typography.Text>
            {resetLink.emailTo && (
              <Button type="primary" onClick={() => void emailLink(resetLink)}>{t('Send by e-mail to {email}', { email: resetLink.emailTo })}</Button>
            )}
          </Flex>
        </LariModal>
      )}

      {deletion && (
        <LariModal
          title={t('Delete {name}?', { name: deletion.user.displayName })}
          onClose={() => setDeletion(null)}
          footer={(
            <FormFooter onCancel={() => setDeletion(null)}>
              <Button
                type="primary"
                danger
                icon={<DeleteOutlined aria-hidden />}
                loading={deletion.busy}
                onClick={() => void deleteUser(deletion.user, deletion.eraseData)}
              >
                {t('Delete user')}
              </Button>
            </FormFooter>
          )}
        >
          <Flex vertical gap="middle">
            <Typography.Paragraph>{t('The account is removed for good and cannot sign in again. The security audit is kept.')}</Typography.Paragraph>
            <Checkbox checked={deletion.eraseData} disabled={deletion.busy} onChange={(event) => setDeletion({ ...deletion, eraseData: event.target.checked })}>
              {t('Also delete their data')}
            </Checkbox>
            <Typography.Text type="secondary">{t('Conversations, memories and the documents they uploaded are erased. This cannot be undone.')}</Typography.Text>
            {deletion.error && <Alert type="error" showIcon role="alert" title={t('Could not delete the user.')} description={deletion.error} />}
          </Flex>
        </LariModal>
      )}

      {filesOf && <UserFilesDialog userId={filesOf.userId} name={filesOf.displayName} onClose={() => setFilesOf(null)} />}

      {creating && (
        <NewUserDialog
          profiles={accessProfiles.profiles}
          maxProfiles={accessProfiles.limits.maxPerUser}
          onClose={() => setCreating(false)}
          onCreated={(created) => void added(created)}
        />
      )}

      {editingUser && draft && (
        <LariModal
          title={editingUser.displayName}
          onClose={closeEditor}
          footer={(
            <FormFooter onCancel={closeEditor}>
              <Button
                type="primary"
                icon={<SaveOutlined aria-hidden />}
                onClick={() => saveUser(editingUser, draft)}
                loading={isSaving}
              >
                {t('Save user')}
              </Button>
            </FormFooter>
          )}
        >
          <Flex vertical gap="middle">
            <Typography.Text type="secondary">{`@${editingUser.userName} · ${editingUser.email} · ${editingUser.authenticationProviders?.map((provider) => (provider === 'Password' ? t('Password') : provider)).join(' + ') || t('Password')}`}</Typography.Text>
            <LariFormToggleField
              label={t('Account')}
              optionLabel={t('Active')}
              control="switch"
              checked={draft.isActive}
              disabled={editingUser.userId === currentUserId}
              hint={editingUser.userId === currentUserId ? t('You cannot deactivate your own account.') : t('An inactive user cannot sign in.')}
              onChange={(checked) => setDraft({ ...draft, isActive: checked })}
            />
            <FormField
              label={t('Access profiles')}
              hint={t('A person can do everything their profiles allow together. Up to {max} profiles.', { max: accessProfiles.limits.maxPerUser })}
            >
              <AccessProfileSelect
                aria-label={t('Access profiles')}
                profiles={accessProfiles.profiles}
                knownRefs={profilesOf(editingUser)}
                value={draft.profileIds}
                maxSelected={accessProfiles.limits.maxPerUser}
                onChange={(profileIds) => setDraft({ ...draft, profileIds })}
              />
            </FormField>
            <EffectivePermissions permissions={effectivePermissions} labelFor={catalog.labelFor} />
            {saveError && <Alert type="error" showIcon role="alert" title={saveError.title ?? t('Could not save the user')} description={saveError.text} />}
          </Flex>
        </LariModal>
      )}
    </Flex>
  );
}

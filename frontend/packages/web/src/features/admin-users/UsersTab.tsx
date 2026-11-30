import React, { useMemo, useRef, useState } from 'react';
import {
  LariFormField as FormField,
  LariFormFooter as FormFooter,
  LariFormToggleField,
} from '../../design-system/components/LariForm';
import { useApiRequest } from '../../hooks/useApiRequest';
import { AccessProfile, AccessProfileRef, UserAccessProfile } from '../../types';
import {
  Avatar,
  Button,
  Flex,
  Input,
  Modal,
  Space,
  Tag,
  Typography,
} from 'antd';
import { LARI_TABLE_SCROLL_PROPS } from '../../design-system/components/LariDataTable';
import { LariTable } from '../../design-system/components/LariTable';
import { LariRowActions } from '../../design-system/components/LariRowActions';
import { LariStatusTag } from '../../design-system/components/LariStatusTag';
import { AccessProfileSelect } from '../admin-access-profiles/AccessProfileSelect';
import { EffectivePermissions } from '../admin-access-profiles/EffectivePermissions';
import { useAccessCatalog } from '../admin-access-profiles/useAccessCatalog';
import { useAccessProfiles } from '../admin-access-profiles/useAccessProfiles';
import { PERMISSIONS } from '../admin/adminPermissions';
import { EditOutlined, SaveOutlined, UserOutlined } from '@ant-design/icons';

const HOST_LEVEL = new Set<string>([PERMISSIONS.tenantsManage, PERMISSIONS.platformView]);

/** The profiles a user holds, with names: the answer's `profiles`, or the bare ids when an older answer has none. */
function profilesOf(user: UserAccessProfile): AccessProfileRef[] {
  if (user.profiles && user.profiles.length > 0) return user.profiles;
  return (user.profileIds ?? []).map((id) => ({ id, name: id, builtIn: false }));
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
}: {
  users: UserAccessProfile[];
  onUsersChange: (users: UserAccessProfile[]) => void;
  currentUserId?: string;
  onNotice: (message: string) => void;
  onError: (message: string | null) => void;
}) {
  const requestJson = useApiRequest();
  const accessProfiles = useAccessProfiles();
  const catalog = useAccessCatalog();
  const [isSaving, setIsSaving] = useState(false);
  const [editingUserId, setEditingUserId] = useState<string | null>(null);
  const [draft, setDraft] = useState<UserDraft | null>(null);
  const [query, setQuery] = useState('');
  const editingUser = users.find((user) => user.userId === editingUserId) || null;
  const filteredUsers = useMemo(() => {
    const needle = query.trim().toLowerCase();
    if (!needle) return users;
    return users.filter((user) => `${user.displayName} ${user.userName} ${user.email}`.toLowerCase().includes(needle));
  }, [query, users]);

  // The dialog is mounted only while a user is edited, so the browser cannot return the focus to the row action by itself.
  const openerRef = useRef<HTMLElement | null>(null);

  const startEditing = (user: UserAccessProfile) => {
    openerRef.current = document.activeElement instanceof HTMLElement ? document.activeElement : null;
    onError(null);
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
      onNotice(`${updated.displayName}'s access updated.`);
    } catch (error) {
      onError(error instanceof Error ? error.message : 'Failed to save.');
    } finally {
      setIsSaving(false);
    }
  };

  return (
    <Flex vertical gap="middle" className="users-tab">
      {/* Users are provisioned by the identity provider; there is nothing to "invite" from here. */}
      <Input.Search value={query} onChange={(event) => setQuery(event.target.value)} placeholder="Search users…" aria-label="Search users" allowClear className="lari-u-width-100-percent lari-u-max-width-420px" />
      <LariTable
        {...LARI_TABLE_SCROLL_PROPS}
        rowKey={(user) => user.userId}
        dataSource={filteredUsers}
        locale={{ emptyText: query ? `No users match “${query}”.` : 'No users found.' }}
        pagination={{ pageSize: 25, hideOnSinglePage: true, showSizeChanger: false }}
        columns={[
          {
            title: 'User',
            key: 'user',
            sorter: (a, b) => a.displayName.localeCompare(b.displayName),
            defaultSortOrder: 'ascend',
            render: (_value, user) => (
              <Space>
                <Avatar icon={<UserOutlined />}>
                  {user.displayName.slice(0, 2).toUpperCase()}
                </Avatar>
                <Flex vertical>
                  <Typography.Text strong>{user.displayName}</Typography.Text>
                  <Typography.Text type="secondary">@{user.userName} · {user.email}</Typography.Text>
                </Flex>
              </Space>
            ),
          },
          {
            title: 'Access profiles',
            key: 'profiles',
            sorter: (a, b) => profilesOf(a).map((profile) => profile.name).join(',').localeCompare(profilesOf(b).map((profile) => profile.name).join(',')),
            render: (_value, user) => {
              const held = profilesOf(user);
              return held.length > 0
                ? <Flex gap={4} wrap>{held.map((profile) => <Tag key={profile.id}>{profile.name}</Tag>)}</Flex>
                : '—';
            },
          },
          {
            title: 'Status',
            key: 'status',
            sorter: (a, b) => Number(a.isActive) - Number(b.isActive),
            render: (_value, user) => <LariStatusTag status={user.isActive ? 'Active' : 'Inactive'} />,
          },
          {
            title: 'Actions',
            key: 'actions',
            fixed: 'right',
            render: (_value, user) => (
              <LariRowActions
                rowLabel={user.displayName}
                actions={[{ key: 'edit', label: 'Edit', icon: <EditOutlined />, primary: true, onClick: () => startEditing(user) }]}
              />
            ),
          },
        ]}
      />

      {editingUser && draft && (
        <Modal
          open
          title={editingUser.displayName}
          onCancel={closeEditor}
          footer={(
            <FormFooter onCancel={closeEditor}>
              <Button
                type="primary"
                icon={<SaveOutlined />}
                onClick={() => saveUser(editingUser, draft)}
                loading={isSaving}
              >
                Save user
              </Button>
            </FormFooter>
          )}
        >
          <Flex vertical gap="middle">
            <Typography.Text type="secondary">{`@${editingUser.userName} · ${editingUser.email} · ${editingUser.authenticationProviders?.join(' + ') || 'Password'}`}</Typography.Text>
            <LariFormToggleField
              label="Account"
              optionLabel="Active"
              control="switch"
              checked={draft.isActive}
              disabled={editingUser.userId === currentUserId}
              hint={editingUser.userId === currentUserId ? 'You cannot deactivate your own account.' : 'An inactive user cannot sign in.'}
              onChange={(checked) => setDraft({ ...draft, isActive: checked })}
            />
            <FormField
              label="Access profiles"
              hint={`A person can do everything their profiles allow together. Up to ${accessProfiles.limits.maxPerUser} profiles.`}
            >
              <AccessProfileSelect
                aria-label="Access profiles"
                profiles={accessProfiles.profiles}
                knownRefs={profilesOf(editingUser)}
                value={draft.profileIds}
                maxSelected={accessProfiles.limits.maxPerUser}
                onChange={(profileIds) => setDraft({ ...draft, profileIds })}
              />
            </FormField>
            <EffectivePermissions permissions={effectivePermissions} labelFor={catalog.labelFor} />
          </Flex>
        </Modal>
      )}
    </Flex>
  );
}

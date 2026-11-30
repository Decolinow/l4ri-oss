import React, { useMemo, useState } from 'react';
import { Flex, Tag, Typography } from 'antd';
import { DeleteOutlined, EditOutlined, EyeOutlined } from '@ant-design/icons';
import { lariIcons } from '../../design-system/icons/lariIcons';
import { LariAlert } from '../../design-system/components/LariAlert';
import { LariDataTable } from '../../design-system/components/LariDataTable';
import type { LariDataTableColumn } from '../../design-system/components/LariDataTable';
import { LariDateTimeCell } from '../../design-system/components/LariDateTimeCell';
import { LariEmptyState } from '../../design-system/components/LariEmptyState';
import { LariLoader } from '../../design-system/components/LariLoader';
import type { LariRowAction } from '../../design-system/components/LariRowActions';
import { AdminLoadFailure } from '../admin/loadFailure';
import type { AccessProfile, ClonedAccessProfile } from '../../types';
import { AccessProfileEditor } from './AccessProfileEditor';
import { CloneAccessProfileDialog } from './CloneAccessProfileDialog';
import { DeleteAccessProfileDialog } from './DeleteAccessProfileDialog';
import { useAccessCatalog } from './useAccessCatalog';
import { useAccessProfiles } from './useAccessProfiles';
import './accessProfiles.css';

interface EditorTarget {
  /** null opens the editor on a new profile. */
  profile: AccessProfile | null;
  dropped?: readonly string[];
}

/**
 * The Access profiles screen (Administration, Governance): the built-in profiles and the tenant's own, with how many users
 * hold each, and the editor, clone and delete flows. Built-in profiles are read-only; a custom one opens in the editor.
 */
export default function AccessProfilesPanel({
  onNotice,
  onError,
  onNavigate,
}: {
  onNotice: (message: string) => void;
  onError: (message: string | null) => void;
  /** The shell's router, for the links of the "Used by" panel. */
  onNavigate?: (path: string) => void;
}) {
  const list = useAccessProfiles();
  const catalog = useAccessCatalog();
  const [editor, setEditor] = useState<EditorTarget | null>(null);
  const [cloning, setCloning] = useState<AccessProfile | null>(null);
  const [deleting, setDeleting] = useState<AccessProfile | null>(null);

  const customCount = useMemo(() => list.profiles.filter((profile) => !profile.builtIn).length, [list.profiles]);
  const limitReached = customCount >= list.limits.maxProfiles;

  const failure = list.error ?? catalog.error;
  if (failure) {
    return (
      <AdminLoadFailure
        error={failure}
        subject="Access profiles"
        onRetry={() => {
          if (list.error) void list.reload();
          if (catalog.error) catalog.reload();
        }}
      />
    );
  }
  // Only the first load replaces the screen: a reload after a save keeps the table, its search and any open dialog.
  if ((list.isLoading && list.profiles.length === 0) || catalog.isLoading || !catalog.catalogue) {
    return <LariLoader variant="page" label="Loading access profiles" />;
  }

  const openNew = () => { onError(null); setEditor({ profile: null }); };

  const rowActions = (profile: AccessProfile): LariRowAction[] => [
    {
      key: profile.builtIn ? 'view' : 'edit',
      label: profile.builtIn ? 'View' : 'Edit',
      icon: profile.builtIn ? <EyeOutlined /> : <EditOutlined />,
      primary: true,
      onClick: () => { onError(null); setEditor({ profile }); },
    },
    {
      key: 'clone',
      label: 'Clone',
      icon: <lariIcons.clone />,
      disabled: limitReached,
      disabledReason: limitReached ? `This tenant has the most custom profiles it can have (${list.limits.maxProfiles}).` : undefined,
      onClick: () => { onError(null); setCloning(profile); },
    },
    ...(profile.builtIn ? [] : [{
      key: 'delete',
      label: 'Delete',
      icon: <DeleteOutlined />,
      danger: true,
      onClick: () => { onError(null); setDeleting(profile); },
    }]),
  ];

  const columns: LariDataTableColumn<AccessProfile>[] = [
    {
      header: 'Name',
      key: 'name',
      sortValue: (profile) => profile.name,
      render: (profile) => (
        <Flex align="center" gap="small" wrap>
          <Typography.Text strong>{profile.name}</Typography.Text>
          {profile.builtIn ? <Tag>Built-in</Tag> : null}
        </Flex>
      ),
    },
    {
      header: 'Description',
      kind: 'text',
      minWidth: 220,
      render: (profile) => profile.description?.trim() || '—',
    },
    {
      header: 'Permissions',
      kind: 'number',
      sortValue: (profile) => profile.permissions.length,
      render: (profile) => profile.permissions.length,
    },
    {
      header: 'Users',
      kind: 'number',
      sortValue: (profile) => profile.userCount ?? 0,
      render: (profile) => profile.userCount ?? 0,
    },
    {
      header: 'Updated',
      kind: 'date',
      sortValue: (profile) => profile.updatedAt ?? '',
      render: (profile) => (profile.builtIn ? '—' : <LariDateTimeCell value={profile.updatedAt} />),
    },
  ];

  return (
    <Flex vertical gap="middle" className="lari-access-profiles">
      {limitReached ? (
        <LariAlert tone="note">{`This tenant has the most custom access profiles it can have (${list.limits.maxProfiles}). Delete one to create another.`}</LariAlert>
      ) : null}

      <LariDataTable
        items={list.profiles}
        getKey={(profile) => profile.id}
        columns={columns}
        rowActions={rowActions}
        maxRowActions={2}
        actionsColumnWidth={104}
        getRowLabel={(profile) => profile.name}
        searchPlaceholder="Search access profiles"
        getSearchText={(profile) => `${profile.name} ${profile.description ?? ''}`}
        newLabel="New access profile"
        // With no custom profile the empty-state panel below carries the one primary action.
        canCreate={customCount > 0 && !limitReached}
        onNew={openNew}
      />

      {customCount === 0 ? (
        <LariEmptyState
          title="No custom access profiles yet"
          description="The built-in profiles cannot be changed. Create a profile to give people exactly the permissions they need, or clone a built-in one to start from it."
          action={limitReached ? undefined : { label: 'New access profile', onClick: openNew }}
        />
      ) : null}

      {editor && catalog.catalogue ? (
        <AccessProfileEditor
          // A fresh editor for each profile, so a clone opens with its own state.
          key={editor.profile?.id ?? 'new'}
          profile={editor.profile}
          catalogue={catalog.catalogue}
          profiles={list.profiles}
          droppedPermissions={editor.dropped}
          onClose={() => setEditor(null)}
          onNavigate={onNavigate}
          onSaved={(saved, created) => {
            setEditor(null);
            void list.reload();
            onNotice(created ? `Access profile “${saved.name}” created.` : `Access profile “${saved.name}” saved.`);
          }}
          onClone={(source) => { setEditor(null); setCloning(source); }}
        />
      ) : null}

      {cloning ? (
        <CloneAccessProfileDialog
          source={cloning}
          onClose={() => setCloning(null)}
          onCloned={(copy: ClonedAccessProfile) => {
            const source = cloning;
            setCloning(null);
            void list.reload();
            onNotice(`Access profile “${copy.name}” created from “${source.name}”.`);
            setEditor({ profile: copy, dropped: copy.droppedPermissions ?? [] });
          }}
        />
      ) : null}

      {deleting ? (
        <DeleteAccessProfileDialog
          profile={deleting}
          onClose={() => setDeleting(null)}
          onNavigate={onNavigate}
          onDeleted={(removed) => {
            setDeleting(null);
            void list.reload();
            onNotice(`Access profile “${removed.name}” deleted.`);
          }}
        />
      ) : null}
    </Flex>
  );
}

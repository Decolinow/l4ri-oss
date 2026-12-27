import React, { useMemo, useState } from 'react';
import { Flex, Tag, Typography } from 'antd';
import { DeleteOutlined, EditOutlined, EyeOutlined } from '@ant-design/icons';
import { lariIcons } from '../../design-system/icons/lariIcons';
import { LariAlert } from '../../design-system/components/LariAlert';
import { LariDataTable } from '../../design-system/components/LariDataTable';
import type { LariDataTableColumn } from '../../design-system/components/LariDataTable';
import { LariDateTimeCell } from '../../design-system/components/LariDateTimeCell';
import { LariEmptyState } from '../../design-system/components/LariEmptyState';
import type { LariRowAction } from '../../design-system/components/LariRowActions';
import { AdminLoadFailure } from '../admin/loadFailure';
import type { AccessProfile, ClonedAccessProfile } from '../../types';
import { AccessProfileEditor } from './AccessProfileEditor';
import { CloneAccessProfileDialog } from './CloneAccessProfileDialog';
import { DeleteAccessProfileDialog } from './DeleteAccessProfileDialog';
import { useAccessCatalog } from './useAccessCatalog';
import { useAccessProfiles } from './useAccessProfiles';
import './accessProfiles.css';
import { LariPageSkeleton } from '../../design-system/components/LariPageSkeleton';
import { t } from '../../i18n';
import { useTestRows } from '../admin/useTestRows';
import { useCanUse } from '../admin/useCanUse';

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
  // Who only manages agents reads the profiles an agent may require.
  const readOnly = !useCanUse()('lari.profiles.manage');
  const list = useAccessProfiles();
  const catalog = useAccessCatalog();
  const [editor, setEditor] = useState<EditorTarget | null>(null);
  const [cloning, setCloning] = useState<AccessProfile | null>(null);
  const [deleting, setDeleting] = useState<AccessProfile | null>(null);

  const customCount = useMemo(() => list.profiles.filter((profile) => !profile.builtIn).length, [list.profiles]);
  const profileRows = useTestRows(list.profiles, (profile) => [profile.name]);
  const limitReached = customCount >= list.limits.maxProfiles;

  const failure = list.error ?? catalog.error;
  if (failure) {
    return (
      <AdminLoadFailure
        error={failure}
        subject={t('Access profiles')}
        onRetry={() => {
          if (list.error) void list.reload();
          if (catalog.error) catalog.reload();
        }}
      />
    );
  }
  // Only the first load replaces the screen: a reload after a save keeps the table, its search and any open dialog.
  if ((list.isLoading && list.profiles.length === 0) || catalog.isLoading || !catalog.catalogue) {
    return <LariPageSkeleton label={t('Loading access profiles')} rows={6} card />;
  }

  const openNew = () => { onError(null); setEditor({ profile: null }); };

  const rowActions = (profile: AccessProfile): LariRowAction[] => [
    {
      key: profile.builtIn || readOnly ? 'view' : 'edit',
      label: profile.builtIn || readOnly ? t('View') : t('Edit'),
      icon: profile.builtIn || readOnly ? <EyeOutlined aria-hidden /> : <EditOutlined aria-hidden />,
      primary: true,
      onClick: () => { onError(null); setEditor({ profile }); },
    },
    ...(readOnly ? [] : [{
      key: 'clone',
      label: t('Clone'),
      icon: <lariIcons.clone aria-hidden />,
      disabled: limitReached,
      disabledReason: limitReached ? t('This organization has the most custom profiles it can have ({max}).', { max: list.limits.maxProfiles }) : undefined,
      onClick: () => { onError(null); setCloning(profile); },
    }]),
    ...(profile.builtIn || readOnly ? [] : [{
      key: 'delete',
      label: t('Delete'),
      icon: <DeleteOutlined aria-hidden />,
      danger: true,
      onClick: () => { onError(null); setDeleting(profile); },
    }]),
  ];

  const columns: LariDataTableColumn<AccessProfile>[] = [
    {
      header: t('Name'),
      key: 'name',
      minWidth: 180,
      sortValue: (profile) => profile.name,
      render: (profile) => (
        <Flex align="center" gap="small" wrap>
          <Typography.Text strong className="access-profile-name">{t(profile.name)}</Typography.Text>
          {profile.builtIn ? <Tag>{t('Built-in')}</Tag> : null}
        </Flex>
      ),
    },
    {
      header: t('Description'), role: 'meta',
      kind: 'text',
      // Kept on a phone too: the list then stacks each profile with its description and people.
      priority: 1,
      minWidth: 220,
      render: (profile) => (profile.description?.trim() ? t(profile.description.trim()) : '—'),
    },
    {
      header: t('Permissions'), role: 'meta',
      kind: 'number',
      sortValue: (profile) => profile.permissions.length,
      render: (profile) => profile.permissions.length,
    },
    {
      header: t('People (inactive and tests included)'), role: 'meta',
      kind: 'number',
      priority: 1,
      sortValue: (profile) => profile.userCount ?? 0,
      render: (profile) => profile.userCount ?? 0,
    },
    {
      header: t('Updated'),
      kind: 'date',
      sortValue: (profile) => profile.updatedAt ?? '',
      render: (profile) => (profile.builtIn ? '—' : <LariDateTimeCell display value={profile.updatedAt} />),
    },
  ];

  return (
    <Flex vertical gap="middle" className="lari-access-profiles">
      {limitReached ? (
        <LariAlert tone="note">{t('This organization has the most custom access profiles it can have ({max}). Delete one to create another.', { max: list.limits.maxProfiles })}</LariAlert>
      ) : null}

      {profileRows.testSwitch}
      <LariDataTable
        items={profileRows.visible}
        getKey={(profile) => profile.id}
        columns={columns}
        rowActions={rowActions}
        maxRowActions={2}
        actionsColumnWidth={104}
        getRowLabel={(profile) => t(profile.name)}
        searchPlaceholder={t('Search access profiles')}
        getSearchText={(profile) => `${profile.name} ${t(profile.name)} ${t(profile.description?.trim() ?? '')}`}
        newLabel={t('New access profile')}
        // With no custom profile the empty-state panel below carries the one primary action.
        canCreate={!readOnly && customCount > 0 && !limitReached}
        onNew={openNew}
      />

      {customCount === 0 && !readOnly ? (
        <LariEmptyState
          title={t('No custom access profiles yet')}
          description={t('The built-in profiles cannot be changed. Create a profile to give people exactly the permissions they need, or clone a built-in one to start from it.')}
          action={limitReached ? undefined : { label: t('New access profile'), onClick: openNew }}
        />
      ) : null}

      {editor && catalog.catalogue ? (
        <AccessProfileEditor
          // A fresh editor for each profile, so a clone opens with its own state.
          key={editor.profile?.id ?? 'new'}
          profile={editor.profile}
          viewOnly={readOnly}
          catalogue={catalog.catalogue}
          profiles={list.profiles}
          droppedPermissions={editor.dropped}
          onClose={() => setEditor(null)}
          onNavigate={onNavigate}
          onSaved={(saved, created) => {
            setEditor(null);
            void list.reload();
            onNotice(created ? t('Access profile “{name}” created.', { name: saved.name }) : t('Access profile “{name}” saved.', { name: saved.name }));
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
            onNotice(t('Access profile “{name}” created from “{source}”.', { name: copy.name, source: source.name }));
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
            onNotice(t('Access profile “{name}” deleted.', { name: removed.name }));
          }}
        />
      ) : null}
    </Flex>
  );
}

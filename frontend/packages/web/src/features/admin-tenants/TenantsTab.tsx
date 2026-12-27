import React, { useCallback, useEffect, useRef, useState } from 'react';
import { useAuth } from '../../app/AuthContext';
import { useApiRequest } from '../../hooks/useApiRequest';
import { AccessProfileRef, AdminTenant } from '../../types';
import { LariStatusTag } from '../../design-system/components/LariStatusTag';
import { normalizeProfileRefs } from '../admin-access-profiles/accessCatalog';
import { AccessProfileSelect, BUILT_IN_PROFILE_IDS } from '../admin-access-profiles/AccessProfileSelect';
import { PERMISSIONS } from '../admin/adminPermissions';
import { AdminLoadFailure, useLoadFailure } from '../admin/loadFailure';
import {
  LariFormField as FormField,
  LariFormGrid as FormGrid,
  LariFormFooter as FormFooter,
  LariFormSection,
  LariFormToggleField,
  describeMissingFields,
} from '../../design-system/components/LariForm';
import { LariCopyChip } from '../../design-system/components/LariCopyChip';
import { LariAlert } from '../../design-system/components/LariAlert';
import { LariDataTable } from '../../design-system/components/LariDataTable';
import type { LariDataTableColumn } from '../../design-system/components/LariDataTable';
import { LariEmptyState } from '../../design-system/components/LariEmptyState';
import { LariModal } from '../../design-system/components/LariModal';
import { LariTabs } from '../../design-system/components/LariTabs';
import type { LariRowAction } from '../../design-system/components/LariRowActions';
import { LariLoader } from '../../design-system/components/LariLoader';
import { useLariConfirm } from '../../design-system/hooks';
import {
  BankOutlined,
  DeleteOutlined,
  PlusOutlined,
  SaveOutlined,
} from '@ant-design/icons';
import {
  Button,
  Card,
  Checkbox,
  Flex,
  Input,
  Select,
  Tooltip,
  Typography,
} from 'antd';
import { LariSectionTitle } from '../../design-system/components/LariSectionTitle';
import { LariPageSkeleton } from '../../design-system/components/LariPageSkeleton';
import { msg, t, tn } from '../../i18n';

interface TenantUserAccess {
  userId: string;
  email: string;
  userName: string;
  displayName: string;
  /** Access profiles the user holds in the target tenant. */
  profileIds?: string[];
  profiles?: AccessProfileRef[];
  /** Effective permissions; only the two host-level ones are editable here. */
  permissions: string[];
  roles?: string[];
  isActive: boolean;
  hasAccess: boolean;
}

/** The two permissions no profile carries: they are granted here, per user, and only by someone who holds them. */
const HOST_LEVEL_GRANTS = [
  { id: PERMISSIONS.tenantsManage, label: msg('Manage organizations') },
  { id: PERMISSIONS.platformView, label: msg('View platform status') },
] as const;

const BUILT_IN_NAMES: Record<string, string> = { administrator: 'Administrator', developer: 'Developer', operator: 'Operator', viewer: 'Viewer' };
const BUILT_IN_REFS: AccessProfileRef[] = BUILT_IN_PROFILE_IDS.map((id) => ({ id, name: BUILT_IN_NAMES[id], builtIn: true }));

interface TenantCatalogResponse {
  tenantMode: 'SingleTenant' | 'MultiTenant';
  firstTenantId: string;
  tenants: AdminTenant[];
}

/** The two views of the Tenants screen; the address keeps the choice as `?view=`. */
export type TenantsViewId = 'tenants' | 'access';

const TENANT_ID_PATTERN = /^[a-z0-9][a-z0-9_-]{0,62}$/i;

export interface TenantFormValues {
  tenantId: string;
  displayName: string;
}

export interface TenantFormErrors {
  tenantId?: string;
  displayName?: string;
}

/** Validation of the add-tenant form; the server stays the authority, this only spares a round trip. */
export function validateTenantForm(values: TenantFormValues, existingIds: readonly string[]): TenantFormErrors {
  const errors: TenantFormErrors = {};
  const id = values.tenantId.trim();
  if (!id) errors.tenantId = t('Enter an organization ID.');
  else if (!TENANT_ID_PATTERN.test(id)) errors.tenantId = t('Use letters, digits, hyphens and underscores, starting with a letter or digit (63 characters at most).');
  else if (existingIds.some((existing) => existing.toLowerCase() === id.toLowerCase())) errors.tenantId = t('An organization with this ID already exists.');
  if (!values.displayName.trim()) errors.displayName = t('Enter a display name.');
  return errors;
}

/** "12 users", "1 user"; a dash when the host does not report the count. */
export function formatUserCount(count: number | undefined): string {
  if (count === undefined) return '—';
  return tn(count, '{count} user', '{count} users', { count });
}

function AddTenantModal({
  existingIds,
  singleTenantMode,
  onClose,
  onCreated,
}: {
  existingIds: string[];
  singleTenantMode: boolean;
  onClose: () => void;
  onCreated: (created: { signInAvailable?: boolean } | undefined, displayName: string) => Promise<void>;
}) {
  const requestJson = useApiRequest();
  const [values, setValues] = useState<TenantFormValues>({ tenantId: '', displayName: '' });
  const [touched, setTouched] = useState<{ tenantId: boolean; displayName: boolean }>({ tenantId: false, displayName: false });
  const [isSaving, setIsSaving] = useState(false);
  const [serverError, setServerError] = useState<string | null>(null);
  const errors = validateTenantForm(values, existingIds);
  const isValid = !errors.tenantId && !errors.displayName;

  const submit = async () => {
    setTouched({ tenantId: true, displayName: true });
    if (!isValid || isSaving) return;
    setIsSaving(true);
    setServerError(null);
    try {
      const displayName = values.displayName.trim();
      const created = await requestJson('/api/admin/tenants', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ tenantId: values.tenantId.trim(), displayName }),
      }) as { signInAvailable?: boolean } | undefined;
      await onCreated(created, displayName);
    } catch (error) {
      setServerError(error instanceof Error ? error.message : t('Failed to create organization.'));
      setIsSaving(false);
    }
  };

  return (
    <LariModal
      title={t('Add organization')}
      icon={<BankOutlined aria-hidden />}
      subtitle={t('The current administrator receives access to the new organization.')}
      onClose={onClose}
      error={serverError}
      footer={(
        <FormFooter
          onCancel={onClose}
          cancelDisabled={isSaving}
          blockedReason={describeMissingFields([
            !values.tenantId.trim() && t('Organization ID'),
            !values.displayName.trim() && t('Display name'),
          ])}
        >
          <Button type="primary" icon={<PlusOutlined aria-hidden />} loading={isSaving} disabled={!isValid} onClick={() => void submit()}>
            {t('Add organization')}
          </Button>
        </FormFooter>
      )}
    >
      <Flex vertical gap="middle">
        {singleTenantMode && (
          <LariAlert tone="info">
            <strong>{t('Single-organization mode.')}</strong>{' '}
            {t('You can prepare more organizations now, but only the first organization accepts sign-in while the organization resolution is single organization. Switch it to multi organization to let users sign in to the others.')}
          </LariAlert>
        )}
        <form
          aria-label={t('Add organization')}
          noValidate
          onSubmit={(event) => { event.preventDefault(); void submit(); }}
        >
          <FormGrid columns={2}>
            <FormField
              label={t('Organization ID')}
              required
              hint={t('Lower-case in the catalog; cannot be changed later.')}
              error={touched.tenantId ? errors.tenantId : undefined}
            >
              <Input
                value={values.tenantId}
                autoFocus
                autoComplete="off"
                maxLength={63}
                onChange={(event) => setValues((current) => ({ ...current, tenantId: event.target.value }))}
                onBlur={() => setTouched((current) => ({ ...current, tenantId: true }))}
              />
            </FormField>
            <FormField
              label={t('Display name')}
              required
              error={touched.displayName ? errors.displayName : undefined}
            >
              <Input
                value={values.displayName}
                autoComplete="off"
                onChange={(event) => setValues((current) => ({ ...current, displayName: event.target.value }))}
                onBlur={() => setTouched((current) => ({ ...current, displayName: true }))}
              />
            </FormField>
          </FormGrid>
        </form>
      </Flex>
    </LariModal>
  );
}

export function TenantsTab({
  view: controlledView,
  accessTenantId: requestedAccessTenantId,
  onViewChange,
  onNotice,
  onError,
}: {
  /** The open view (address `?view=`); when omitted the tab keeps it itself, starting on the tenant list. */
  view?: TenantsViewId;
  /** The tenant the Access view is filtered on (address `?tenant=`). */
  accessTenantId?: string;
  onViewChange?: (view: TenantsViewId, tenantId?: string) => void;
  onNotice: (message: string) => void;
  onError: (message: string | null) => void;
}) {
  const requestJson = useApiRequest();
  const { profile, authStatus, refreshAuthStatus, availableTenants, switchTenant } = useAuth();
  const [catalog, setCatalog] = useState<TenantCatalogResponse | null>(null);
  const [isSaving, setIsSaving] = useState(false);
  const [isAddOpen, setIsAddOpen] = useState(false);
  const [signInNote, setSignInNote] = useState<string | null>(null);
  const [accessUsers, setAccessUsers] = useState<TenantUserAccess[]>([]);
  const [accessTenantId, setAccessTenantId] = useState('');
  const [accessUserId, setAccessUserId] = useState('');
  const [isAccessLoading, setIsAccessLoading] = useState(false);
  const [ownView, setOwnView] = useState<TenantsViewId>('tenants');
  const view = controlledView ?? ownView;
  const addButton = useRef<HTMLButtonElement>(null);
  const selectedTenantRef = useRef('');

  const loadCatalog = useCallback(async () => {
    const result = await requestJson('/api/admin/tenants') as TenantCatalogResponse;
    setCatalog(result);
  }, [requestJson]);

  const loadFailure = useLoadFailure();

  useEffect(() => {
    loadCatalog().catch(loadFailure.fail);
  }, [loadCatalog, loadFailure.fail, loadFailure.attempt]);

  const loadAccess = useCallback(async (targetTenantId: string) => {
    if (!targetTenantId) {
      setAccessUsers([]);
      setAccessUserId('');
      return;
    }
    setIsAccessLoading(true);
    try {
      const result = await requestJson(`/api/admin/tenants/${encodeURIComponent(targetTenantId)}/access`) as { users: TenantUserAccess[] };
      if (selectedTenantRef.current !== targetTenantId) return;
      setAccessUsers(result.users);
      setAccessUserId((current) => result.users.some((user) => user.userId === current) ? current : result.users[0]?.userId || '');
    } finally {
      if (selectedTenantRef.current === targetTenantId) setIsAccessLoading(false);
    }
  }, [requestJson]);

  const selectAccessTenant = useCallback((value: string) => {
    selectedTenantRef.current = value;
    setAccessTenantId(value);
    setAccessUsers([]);
    setAccessUserId('');
    loadAccess(value).catch((error) => onError(error instanceof Error ? error.message : t('Failed to load access.')));
  }, [loadAccess, onError]);

  // The address can name the tenant (`?view=access&tenant=acme`), for the link in the Users column and for back/forward.
  useEffect(() => {
    if (requestedAccessTenantId && requestedAccessTenantId !== selectedTenantRef.current) {
      selectAccessTenant(requestedAccessTenantId);
    }
  }, [requestedAccessTenantId, selectAccessTenant]);

  const changeView = useCallback((next: TenantsViewId, tenantId?: string) => {
    setOwnView(next);
    onViewChange?.(next, tenantId);
  }, [onViewChange]);

  const openAccess = (tenant: AdminTenant) => {
    selectAccessTenant(tenant.id);
    changeView('access', tenant.id);
  };

  const selectedAccessUser = accessUsers.find((user) => user.userId === accessUserId);
  // No endpoint lists the profiles of another tenant: offer the built-ins (the same everywhere) plus the profiles the access
  // answer names. Ids resolve in the target tenant, which refuses one it does not have (profile_not_found).
  const profileChoices = React.useMemo(() => {
    const byId = new Map<string, AccessProfileRef>(BUILT_IN_REFS.map((ref) => [ref.id, ref]));
    for (const user of accessUsers) for (const ref of normalizeProfileRefs(user.profiles)) byId.set(ref.id, ref);
    return Array.from(byId.values());
  }, [accessUsers]);
  const updateAccessUser = (patch: Partial<TenantUserAccess>) =>
    setAccessUsers((users) => users.map((user) => user.userId === accessUserId ? { ...user, ...patch, hasAccess: true } : user));

  const saveAccess = async () => {
    if (!selectedAccessUser || !accessTenantId) return;
    setIsSaving(true);
    try {
      await requestJson(`/api/admin/tenants/${encodeURIComponent(accessTenantId)}/access/${selectedAccessUser.userId}`, {
        method: 'PUT',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({
          isActive: selectedAccessUser.isActive,
          profileIds: selectedAccessUser.profileIds ?? [],
          // The only permissions this request accepts are the two host-level ones.
          permissions: selectedAccessUser.permissions.filter((permission) => HOST_LEVEL_GRANTS.some((grant) => grant.id === permission.toLowerCase())),
        }),
      });
      await loadAccess(accessTenantId);
      // Granting or revoking access changes the member count of the tenant.
      await loadCatalog().catch(() => undefined);
      onNotice(t('Organization access updated.'));
    } catch (error) {
      onError(error instanceof Error ? error.message : t('Failed to update organization access.'));
    } finally {
      setIsSaving(false);
    }
  };

  const isConfirmingMode = useRef(false);
  const { confirm } = useLariConfirm();

  const updateMode = async (mode: 'SingleTenant' | 'MultiTenant') => {
    // One confirmation at a time: a second change while the dialog is open must not stack another one.
    if (isConfirmingMode.current) return;
    isConfirmingMode.current = true;
    const description = mode === 'SingleTenant'
      ? t('Single-organization always uses the first organization, so users can no longer switch between organizations. This applies to everyone immediately.')
      : t('Multi-organization lets authorized users switch between the organizations they have access to. This applies to everyone immediately.');
    const accepted = await confirm(description, {
      title: mode === 'SingleTenant' ? t('Change organization resolution to single organization?') : t('Change organization resolution to multi organization?'),
      confirmLabel: t('Change mode'),
      danger: false,
    }).finally(() => { isConfirmingMode.current = false; });
    if (!accepted) return;
    setIsSaving(true);
    onError(null);
    try {
      await requestJson('/api/admin/tenants/mode', {
        method: 'PUT',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ tenantMode: mode }),
      });
      await loadCatalog();
      await refreshAuthStatus(profile?.tenantId);
      setSignInNote(null);
      onNotice(mode === 'SingleTenant' ? t('Organization mode changed to single-organization.') : t('Organization mode changed to multi-organization.'));
    } catch (error) {
      onError(error instanceof Error ? error.message : t('Failed to update organization mode.'));
    } finally {
      setIsSaving(false);
    }
  };

  const closeAddModal = () => {
    setIsAddOpen(false);
    // The modal is unmounted, not hidden, so focus is handed back to the button that opened it explicitly.
    window.setTimeout(() => addButton.current?.focus(), 0);
  };

  const handleCreated = async (created: { signInAvailable?: boolean } | undefined, displayName: string) => {
    await loadCatalog();
    closeAddModal();
    if (created?.signInAvailable === false) {
      setSignInNote(t('{name} was created, but nobody can sign in to it yet: the organization resolution is single organization, so only the first organization accepts sign-in. Switch it to multi organization on the Access view.', { name: displayName }));
      onNotice(t('Organization created and administrator access provisioned. Nobody can sign in to it until the organization resolution is switched to multi organization.'));
    } else {
      setSignInNote(null);
      onNotice(t('Organization created and administrator access provisioned.'));
    }
  };

  const updateTenant = async (tenant: AdminTenant, patch: Partial<AdminTenant>) => {
    try {
      const updated = await requestJson(`/api/admin/tenants/${tenant.id}`, {
        method: 'PUT',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({
          displayName: patch.displayName ?? tenant.displayName,
          status: patch.status ?? tenant.status,
        }),
      }) as AdminTenant;
      setCatalog((current) => current && {
        ...current,
        tenants: current.tenants.map((candidate) =>
          candidate.id === updated.id ? { ...candidate, ...updated } : candidate),
      });
      onNotice(t('Organization updated.'));
    } catch (error) {
      onError(error instanceof Error ? error.message : t('Failed to update organization.'));
    }
  };

  const deleteTenant = async (tenant: AdminTenant) => {
    if (tenant.isFirst) return;
    try {
      await requestJson(`/api/admin/tenants/${tenant.id}`, { method: 'DELETE' });
      await loadCatalog();
      if (selectedTenantRef.current === tenant.id) selectAccessTenant('');
      onNotice(t('Organization deleted.'));
    } catch (error) {
      onError(error instanceof Error ? error.message : t('Failed to delete organization.'));
    }
  };

  if (loadFailure.failure) {
    return <AdminLoadFailure error={loadFailure.failure.error} subject={t('Organizations')} onRetry={loadFailure.retry} />;
  }

  if (!catalog) {
    return <LariPageSkeleton label={t('Loading organizations')} rows={6} card />;
  }

  const currentMode = catalog.tenantMode || authStatus.tenantMode;
  const tenants = [...catalog.tenants].sort((left, right) => left.displayName.localeCompare(right.displayName));
  const selectedTenant = catalog.tenants.find((tenant) => tenant.id === accessTenantId);

  const columns: LariDataTableColumn<AdminTenant>[] = [
    {
      header: t('Name'),
      key: 'name',
      sortValue: (tenant) => tenant.displayName.toLowerCase(),
      // The id is shown only when it says something the name does not ("default" / "default" would be the same word twice).
      render: (tenant) => <Flex vertical>
        <Typography.Text strong>{tenant.id === 'default' && tenant.displayName === 'default' ? t('Main organization') : tenant.displayName}</Typography.Text>
        {tenant.id.trim().toLowerCase() !== tenant.displayName.trim().toLowerCase() && <LariCopyChip value={tenant.id} label={t('organization id')} />}
      </Flex>,
    },
    {
      header: t('Status'),
      key: 'status',
      sortValue: (tenant) => tenant.status,
      render: (tenant) => <Flex vertical gap="small" align="start">
        {tenant.isFirst && tenant.status === 'Active' ? (
          // The first tenant cannot be suspended: a locked value is shown as a value, not as an input that looks broken.
          <Tooltip title={t('The first organization must stay active.')}><span><LariStatusTag status="Active" labels={{ Active: t('Active') }} /></span></Tooltip>
        ) : (
          <Select
            aria-label={t('Status for {name}', { name: tenant.displayName })}
            value={tenant.status}
            options={[{ value: 'Active', label: t('Active') }, { value: 'Suspended', label: t('Suspended') }]}
            onChange={(value) => updateTenant(tenant, { status: value as AdminTenant['status'] })}
          />
        )}
        {(tenant.status as string) === 'Deleted' && <LariStatusTag status="Deleted" tone="error" labels={{ Deleted: t('Deleted') }} />}
      </Flex>,
    },
    {
      header: t('Log hash'),
      key: 'tenantHash',
      // A hash for support and log searches: it lives in the row detail, not in the scan line of the list.
      role: 'detail',
      render: (tenant) => tenant.tenantHash
        ? <Typography.Text code copyable={{ tooltips: [t('Copy the log hash'), t('Copied')] }} data-testid="tenant-hash">{tenant.tenantHash}</Typography.Text>
        : <Typography.Text type="secondary">-</Typography.Text>,
    },
    {
      header: t('Users'),
      key: 'users',
      align: 'right',
      sortValue: (tenant) => tenant.userCount ?? -1,
      render: (tenant) => tenant.userCount === undefined
        ? <Typography.Text type="secondary">—</Typography.Text>
        : <Button
          type="link"
          aria-label={t('Manage access for {name}: {count}', { name: tenant.displayName, count: formatUserCount(tenant.userCount) })}
          title={t('Open the access list of this organization')}
          onClick={() => openAccess(tenant)}
        >
          {tenant.userCount}
        </Button>,
    },
    {
      header: t('Context'),
      key: 'context',
      render: (tenant) => availableTenants.some((candidate) => candidate.tenantId === tenant.id)
        ? profile?.tenantId === tenant.id
          ? <Typography.Text type="secondary">{t('Current organization')}</Typography.Text>
          : <Button type="link" aria-label={t('Switch to this organization: {name}', { name: tenant.displayName })} onClick={() => switchTenant(tenant.id)}>{t('Switch to this organization')}</Button>
        : tenant.isFirst ? t('First organization') : t('Not assigned'),
    },
  ];

  const rowActions = (tenant: AdminTenant): LariRowAction[] => [{
    key: 'delete',
    label: t('Delete'),
    icon: <DeleteOutlined aria-hidden />,
    danger: true,
    disabled: tenant.isFirst,
    disabledReason: t('The first organization is protected from deletion.'),
    onClick: () => void deleteTenant(tenant),
    confirm: {
      title: t('Delete {name}?', { name: tenant.displayName }),
      description: t('The organization {name} and its configuration will be removed. This cannot be undone.', { name: tenant.displayName }),
      okText: t('Delete'),
    },
  }];

  const tenantsPanel = (
    <Card
      title={t('Organization catalog')}
      extra={<Button ref={addButton} type="primary" icon={<PlusOutlined aria-hidden />} onClick={() => setIsAddOpen(true)}>{t('Add organization')}</Button>}
    >
      <Typography.Paragraph>
        {t('The first organization is protected from deletion. The Users column counts the active members of an organization; open it to manage their access.')}
      </Typography.Paragraph>
      <LariDataTable<AdminTenant>
        items={tenants}
        getKey={(tenant) => tenant.id}
        columns={columns}
        rowActions={rowActions}
        getRowLabel={(tenant) => tenant.displayName}
        getSearchText={(tenant) => `${tenant.displayName} ${tenant.id}`}
        searchPlaceholder={t('Search organizations…')}
        emptyState={(
          <LariEmptyState
            title={t('No organizations yet')}
            description={t('The organization catalog is empty. Add the first organization to start; the current administrator receives access to it.')}
            action={{ label: t('Add organization'), onClick: () => setIsAddOpen(true) }}
          />
        )}
      />
    </Card>
  );

  const accessPanel = (
    <Card>
      <Flex vertical gap="large">
        <LariFormSection
          title={t('Organization resolution')}
          description={t('Single-organization always uses the first organization. Multi-organization allows authorized users to switch context. This applies to everyone immediately.')}
        >
          <FormField label={t('Mode')}>
            <Select
              aria-label={t('Organization resolution mode')}
              className="tenant-mode-select"
              value={currentMode}
              disabled={isSaving}
              options={[
                { value: 'SingleTenant', label: t('Single organization') },
                { value: 'MultiTenant', label: t('Multi organization') },
              ]}
              onChange={(value) => updateMode(value as 'SingleTenant' | 'MultiTenant')}
            />
          </FormField>
        </LariFormSection>
        <LariFormSection
          title={t('Grant access to an organization')}
          description={t('Give a user from the current organization access to another organization and choose their access profiles there.')}
        >
        <Flex vertical gap="middle">
        {tenants.length === 0 ? (
          <LariEmptyState
            title={t('No organizations yet')}
            description={t('Add an organization on the Organizations view first; access is granted per organization.')}
            action={{ label: t('Go to Organizations'), onClick: () => changeView('tenants') }}
          />
        ) : (
          <>
            {selectedTenant && (
              <LariSectionTitle className="tenant-access-header">
                {selectedTenant.displayName} · {formatUserCount(selectedTenant.userCount)}
              </LariSectionTitle>
            )}
            <FormGrid columns={2}>
              <FormField label={t('Organization')}>
                <Select
                  aria-label={t('Organization to grant access')}
                  popupMatchSelectWidth={false}
                  placement="bottomLeft"
                  classNames={{ popup: { root: 'tenant-select-popup' } }}
                  value={accessTenantId || undefined}
                  placeholder={t('Select an organization')}
                  options={tenants.map((tenant) => ({
                    value: tenant.id,
                    label: `${tenant.displayName} · ${formatUserCount(tenant.userCount)}`,
                  }))}
                  onChange={(value) => {
                    selectAccessTenant(value);
                    onViewChange?.('access', value);
                  }}
                />
              </FormField>
              <FormField label={t('User')}>
                <Select
                  aria-label={t('User to grant access')}
                  popupMatchSelectWidth={false}
                  placement="bottomLeft"
                  classNames={{ popup: { root: 'tenant-select-popup' } }}
                  value={accessUserId || undefined}
                  disabled={!accessUsers.length}
                  loading={isAccessLoading}
                  placeholder={accessTenantId ? t('Select a user') : t('Select an organization first')}
                  options={accessUsers.map((user) => ({ value: user.userId, label: `${user.displayName} · ${user.email}` }))}
                  onChange={setAccessUserId}
                />
              </FormField>
            </FormGrid>
            {isAccessLoading && <LariLoader variant="page" label={t('Loading access...')} />}
            {!accessTenantId && (
              <LariEmptyState
                title={t('No organization selected')}
                description={t('Choose an organization to see which users of the current organization can access it.')}
              />
            )}
            {accessTenantId && !isAccessLoading && accessUsers.length === 0 && (
              <LariEmptyState
                title={t('No users to grant')}
                description={t('The current organization has no users that could be given access to this organization.')}
              />
            )}
            {selectedAccessUser && <Flex vertical gap="middle">
              <LariFormToggleField
                label={t('Access')}
                optionLabel={t('Active access')}
                control="switch"
                checked={selectedAccessUser.isActive}
                hint={t('An inactive grant keeps the profiles but gives no access to this organization.')}
                onChange={(checked) => setAccessUsers((users) => users.map((user) => user.userId === accessUserId ? { ...user, isActive: checked } : user))}
              />
              <FormField label={t('Access profiles')} hint={t('The profiles are looked up in the selected organization; the built-in ones exist in every organization.')}>
                <AccessProfileSelect
                  aria-label={t('Organization access profiles')}
                  profiles={profileChoices}
                  knownRefs={normalizeProfileRefs(selectedAccessUser.profiles)}
                  value={selectedAccessUser.profileIds ?? []}
                  onChange={(values) => updateAccessUser({ profileIds: values })}
                />
              </FormField>
              <FormField label={t('Server-level permissions')} hint={t('Granted to the person, never through a profile. You can grant only the ones you hold.')}>
                <Flex vertical>
                  {HOST_LEVEL_GRANTS.map((grant) => (
                    <Checkbox
                      key={grant.id}
                      checked={selectedAccessUser.permissions.some((permission) => permission.toLowerCase() === grant.id)}
                      onChange={(event) => updateAccessUser({
                        permissions: event.target.checked
                          ? [...selectedAccessUser.permissions, grant.id]
                          : selectedAccessUser.permissions.filter((permission) => permission.toLowerCase() !== grant.id),
                      })}
                    >
                      {t(grant.label)}
                    </Checkbox>
                  ))}
                </Flex>
              </FormField>
              <FormFooter>
                <Button type="primary" icon={<SaveOutlined aria-hidden />} loading={isSaving} onClick={saveAccess}>
                  {t('Save access')}
                </Button>
              </FormFooter>
            </Flex>}
          </>
        )}
        </Flex>
        </LariFormSection>
      </Flex>
    </Card>
  );

  return (
    <Flex vertical gap="large">
      {signInNote && (
        <LariAlert
          tone="info"
          action={{ label: t('Open Access'), onClick: () => changeView('access', accessTenantId || undefined) }}
          onDismiss={() => setSignInNote(null)}
        >
          {signInNote}
        </LariAlert>
      )}

      {/* Both panels stay mounted once opened and the inactive one is hidden, so the table's search and sort and the selected tenant survive a switch. */}
      <LariTabs
        keepMounted
        ariaLabel={t('Organization views')}
        activeId={view}
        onChange={(id) => changeView(id as TenantsViewId, id === 'access' ? accessTenantId || undefined : undefined)}
        tabs={[
          { id: 'tenants', label: t('Organizations'), count: tenants.length, children: tenantsPanel },
          { id: 'access', label: t('Access'), children: accessPanel },
        ]}
      />

      {isAddOpen && (
        <AddTenantModal
          existingIds={catalog.tenants.map((tenant) => tenant.id)}
          singleTenantMode={currentMode === 'SingleTenant'}
          onClose={closeAddModal}
          onCreated={handleCreated}
        />
      )}
    </Flex>
  );
}

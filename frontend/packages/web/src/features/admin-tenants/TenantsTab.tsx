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
  { id: PERMISSIONS.tenantsManage, label: 'Manage tenants' },
  { id: PERMISSIONS.platformView, label: 'View platform status' },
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
  if (!id) errors.tenantId = 'Enter a tenant ID.';
  else if (!TENANT_ID_PATTERN.test(id)) errors.tenantId = 'Use letters, digits, hyphens and underscores, starting with a letter or digit (63 characters at most).';
  else if (existingIds.some((existing) => existing.toLowerCase() === id.toLowerCase())) errors.tenantId = 'A tenant with this ID already exists.';
  if (!values.displayName.trim()) errors.displayName = 'Enter a display name.';
  return errors;
}

/** "12 users", "1 user"; a dash when the host does not report the count. */
export function formatUserCount(count: number | undefined): string {
  if (count === undefined) return '—';
  return `${count} ${count === 1 ? 'user' : 'users'}`;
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
      setServerError(error instanceof Error ? error.message : 'Failed to create tenant.');
      setIsSaving(false);
    }
  };

  return (
    <LariModal
      title="Add tenant"
      icon={<BankOutlined />}
      subtitle="The current administrator receives access to the new tenant."
      onClose={onClose}
      error={serverError}
      footer={(
        <FormFooter
          onCancel={onClose}
          cancelDisabled={isSaving}
          blockedReason={describeMissingFields([
            !values.tenantId.trim() && 'Tenant ID',
            !values.displayName.trim() && 'Display name',
          ])}
        >
          <Button type="primary" icon={<PlusOutlined />} loading={isSaving} disabled={!isValid} onClick={() => void submit()}>
            Add tenant
          </Button>
        </FormFooter>
      )}
    >
      <Flex vertical gap="middle">
        {singleTenantMode && (
          <LariAlert tone="info">
            <strong>Single-tenant mode.</strong>{' '}
            You can prepare more tenants now, but only the first tenant accepts sign-in while the tenant resolution is single tenant.
            Switch it to multi tenant to let users sign in to the others.
          </LariAlert>
        )}
        <form
          aria-label="Add tenant"
          noValidate
          onSubmit={(event) => { event.preventDefault(); void submit(); }}
        >
          <FormGrid columns={2}>
            <FormField
              label="Tenant ID"
              required
              hint="Lower-case in the catalog; cannot be changed later."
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
              label="Display name"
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
    loadAccess(value).catch((error) => onError(error instanceof Error ? error.message : 'Failed to load access.'));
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
      onNotice('Tenant access updated.');
    } catch (error) {
      onError(error instanceof Error ? error.message : 'Failed to update tenant access.');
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
      ? 'Single-tenant always uses the first tenant, so users can no longer switch between tenants. This applies to everyone immediately.'
      : 'Multi-tenant lets authorized users switch between the tenants they have access to. This applies to everyone immediately.';
    const accepted = await confirm(description, {
      title: `Change tenant resolution to ${mode === 'SingleTenant' ? 'single' : 'multi'} tenant?`,
      confirmLabel: 'Change mode',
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
      onNotice(`Tenant mode changed to ${mode === 'SingleTenant' ? 'single' : 'multi'}-tenant.`);
    } catch (error) {
      onError(error instanceof Error ? error.message : 'Failed to update tenant mode.');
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
      setSignInNote(`${displayName} was created, but nobody can sign in to it yet: the tenant resolution is single tenant, so only the first tenant accepts sign-in. Switch it to multi tenant on the Access view.`);
      onNotice('Tenant created and administrator access provisioned. Nobody can sign in to it until the tenant resolution is switched to multi tenant.');
    } else {
      setSignInNote(null);
      onNotice('Tenant created and administrator access provisioned.');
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
      onNotice('Tenant updated.');
    } catch (error) {
      onError(error instanceof Error ? error.message : 'Failed to update tenant.');
    }
  };

  const deleteTenant = async (tenant: AdminTenant) => {
    if (tenant.isFirst) return;
    try {
      await requestJson(`/api/admin/tenants/${tenant.id}`, { method: 'DELETE' });
      await loadCatalog();
      if (selectedTenantRef.current === tenant.id) selectAccessTenant('');
      onNotice('Tenant deleted.');
    } catch (error) {
      onError(error instanceof Error ? error.message : 'Failed to delete tenant.');
    }
  };

  if (loadFailure.failure) {
    return <AdminLoadFailure error={loadFailure.failure.error} subject="Tenants" onRetry={loadFailure.retry} />;
  }

  if (!catalog) {
    return <LariLoader variant="page" label="Loading tenants..." />;
  }

  const currentMode = catalog.tenantMode || authStatus.tenantMode;
  const tenants = [...catalog.tenants].sort((left, right) => left.displayName.localeCompare(right.displayName));
  const selectedTenant = catalog.tenants.find((tenant) => tenant.id === accessTenantId);

  const columns: LariDataTableColumn<AdminTenant>[] = [
    {
      header: 'Name',
      key: 'name',
      sortValue: (tenant) => tenant.displayName.toLowerCase(),
      // The id is shown only when it says something the name does not ("default" / "default" would be the same word twice).
      render: (tenant) => <Flex vertical>
        <Typography.Text strong>{tenant.displayName}</Typography.Text>
        {tenant.id.trim().toLowerCase() !== tenant.displayName.trim().toLowerCase() && <LariCopyChip value={tenant.id} label="tenant id" />}
      </Flex>,
    },
    {
      header: 'Status',
      key: 'status',
      sortValue: (tenant) => tenant.status,
      render: (tenant) => <Flex vertical gap="small" align="start">
        {tenant.isFirst && tenant.status === 'Active' ? (
          // The first tenant cannot be suspended: a locked value is shown as a value, not as an input that looks broken.
          <Tooltip title="The first tenant must stay active."><span><LariStatusTag status="Active" /></span></Tooltip>
        ) : (
          <Select
            aria-label={`Status for ${tenant.displayName}`}
            value={tenant.status}
            options={[{ value: 'Active', label: 'Active' }, { value: 'Suspended', label: 'Suspended' }]}
            onChange={(value) => updateTenant(tenant, { status: value as AdminTenant['status'] })}
          />
        )}
        {(tenant.status as string) === 'Deleted' && <LariStatusTag status="Deleted" tone="error" />}
      </Flex>,
    },
    {
      header: 'Log hash',
      key: 'tenantHash',
      render: (tenant) => tenant.tenantHash
        ? <Typography.Text code copyable={{ tooltips: ['Copy the log hash', 'Copied'] }} data-testid="tenant-hash">{tenant.tenantHash}</Typography.Text>
        : <Typography.Text type="secondary">-</Typography.Text>,
    },
    {
      header: 'Users',
      key: 'users',
      align: 'right',
      sortValue: (tenant) => tenant.userCount ?? -1,
      render: (tenant) => tenant.userCount === undefined
        ? <Typography.Text type="secondary">—</Typography.Text>
        : <Button
          type="link"
          aria-label={`Manage access for ${tenant.displayName}: ${formatUserCount(tenant.userCount)}`}
          title="Open the access list of this tenant"
          onClick={() => openAccess(tenant)}
        >
          {tenant.userCount}
        </Button>,
    },
    {
      header: 'Context',
      key: 'context',
      render: (tenant) => availableTenants.some((candidate) => candidate.tenantId === tenant.id)
        ? profile?.tenantId === tenant.id
          ? <Typography.Text type="secondary">Current tenant</Typography.Text>
          : <Button type="link" aria-label={`Switch to this tenant: ${tenant.displayName}`} onClick={() => switchTenant(tenant.id)}>Switch to this tenant</Button>
        : tenant.isFirst ? 'First tenant' : 'Not assigned',
    },
  ];

  const rowActions = (tenant: AdminTenant): LariRowAction[] => [{
    key: 'delete',
    label: 'Delete',
    icon: <DeleteOutlined />,
    danger: true,
    disabled: tenant.isFirst,
    disabledReason: 'The first tenant is protected from deletion.',
    onClick: () => void deleteTenant(tenant),
    confirm: {
      title: `Delete ${tenant.displayName}?`,
      description: `The tenant ${tenant.displayName} and its configuration will be removed. This cannot be undone.`,
      okText: 'Delete',
    },
  }];

  const tenantsPanel = (
    <Card
      title="Tenant catalog"
      extra={<Button ref={addButton} type="primary" icon={<PlusOutlined />} onClick={() => setIsAddOpen(true)}>Add tenant</Button>}
    >
      <Typography.Paragraph>
        The first tenant is protected from deletion. The Users column counts the active members of a tenant; open it to manage their access.
      </Typography.Paragraph>
      <LariDataTable<AdminTenant>
        items={tenants}
        getKey={(tenant) => tenant.id}
        columns={columns}
        rowActions={rowActions}
        getRowLabel={(tenant) => tenant.displayName}
        getSearchText={(tenant) => `${tenant.displayName} ${tenant.id}`}
        searchPlaceholder="Search tenants…"
        emptyState={(
          <LariEmptyState
            title="No tenants yet"
            description="The tenant catalog is empty. Add the first tenant to start; the current administrator receives access to it."
            action={{ label: 'Add tenant', onClick: () => setIsAddOpen(true) }}
          />
        )}
      />
    </Card>
  );

  const accessPanel = (
    <Card>
      <Flex vertical gap="large">
        <LariFormSection
          title="Tenant resolution"
          description="Single-tenant always uses the first tenant. Multi-tenant allows authorized users to switch context. This applies to everyone immediately."
        >
          <FormField label="Mode">
            <Select
              aria-label="Tenant resolution mode"
              className="tenant-mode-select"
              value={currentMode}
              disabled={isSaving}
              options={[
                { value: 'SingleTenant', label: 'Single tenant' },
                { value: 'MultiTenant', label: 'Multi tenant' },
              ]}
              onChange={(value) => updateMode(value as 'SingleTenant' | 'MultiTenant')}
            />
          </FormField>
        </LariFormSection>
        <LariFormSection
          title="Grant access to a tenant"
          description="Give a user from the current tenant access to another tenant and choose their access profiles there."
        >
        <Flex vertical gap="middle">
        {tenants.length === 0 ? (
          <LariEmptyState
            title="No tenants yet"
            description="Add a tenant on the Tenants view first; access is granted per tenant."
            action={{ label: 'Go to Tenants', onClick: () => changeView('tenants') }}
          />
        ) : (
          <>
            {selectedTenant && (
              <Typography.Title level={5} className="tenant-access-header">
                {selectedTenant.displayName} · {formatUserCount(selectedTenant.userCount)}
              </Typography.Title>
            )}
            <FormGrid columns={2}>
              <FormField label="Tenant">
                <Select
                  aria-label="Tenant to grant access"
                  popupMatchSelectWidth={false}
                  placement="bottomLeft"
                  classNames={{ popup: { root: 'tenant-select-popup' } }}
                  value={accessTenantId || undefined}
                  placeholder="Select a tenant"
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
              <FormField label="User">
                <Select
                  aria-label="User to grant access"
                  popupMatchSelectWidth={false}
                  placement="bottomLeft"
                  classNames={{ popup: { root: 'tenant-select-popup' } }}
                  value={accessUserId || undefined}
                  disabled={!accessUsers.length}
                  loading={isAccessLoading}
                  placeholder={accessTenantId ? 'Select a user' : 'Select a tenant first'}
                  options={accessUsers.map((user) => ({ value: user.userId, label: `${user.displayName} · ${user.email}` }))}
                  onChange={setAccessUserId}
                />
              </FormField>
            </FormGrid>
            {isAccessLoading && <LariLoader variant="page" label="Loading access..." />}
            {!accessTenantId && (
              <LariEmptyState
                title="No tenant selected"
                description="Choose a tenant to see which users of the current tenant can access it."
              />
            )}
            {accessTenantId && !isAccessLoading && accessUsers.length === 0 && (
              <LariEmptyState
                title="No users to grant"
                description="The current tenant has no users that could be given access to this tenant."
              />
            )}
            {selectedAccessUser && <Flex vertical gap="middle">
              <LariFormToggleField
                label="Access"
                optionLabel="Active access"
                control="switch"
                checked={selectedAccessUser.isActive}
                hint="An inactive grant keeps the profiles but gives no access to this tenant."
                onChange={(checked) => setAccessUsers((users) => users.map((user) => user.userId === accessUserId ? { ...user, isActive: checked } : user))}
              />
              <FormField label="Access profiles" hint="The profiles are looked up in the selected tenant; the built-in ones exist in every tenant.">
                <AccessProfileSelect
                  aria-label="Tenant access profiles"
                  profiles={profileChoices}
                  knownRefs={normalizeProfileRefs(selectedAccessUser.profiles)}
                  value={selectedAccessUser.profileIds ?? []}
                  onChange={(values) => updateAccessUser({ profileIds: values })}
                />
              </FormField>
              <FormField label="Host-level permissions" hint="Granted to the person, never through a profile. You can grant only the ones you hold.">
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
                      {grant.label}
                    </Checkbox>
                  ))}
                </Flex>
              </FormField>
              <FormFooter>
                <Button type="primary" icon={<SaveOutlined />} loading={isSaving} onClick={saveAccess}>
                  Save access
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
          action={{ label: 'Open Access', onClick: () => changeView('access', accessTenantId || undefined) }}
          onDismiss={() => setSignInNote(null)}
        >
          {signInNote}
        </LariAlert>
      )}

      {/* Both panels stay mounted once opened and the inactive one is hidden, so the table's search and sort and the selected tenant survive a switch. */}
      <LariTabs
        keepMounted
        ariaLabel="Tenant views"
        activeId={view}
        onChange={(id) => changeView(id as TenantsViewId, id === 'access' ? accessTenantId || undefined : undefined)}
        tabs={[
          { id: 'tenants', label: 'Tenants', count: tenants.length, children: tenantsPanel },
          { id: 'access', label: 'Access', children: accessPanel },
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

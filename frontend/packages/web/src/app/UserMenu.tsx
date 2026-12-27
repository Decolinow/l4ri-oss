import React from 'react';
import { Dropdown } from 'antd';
import type { MenuProps } from 'antd';
import { Building2, ChevronDown, Home, LogOut, SlidersHorizontal } from 'lucide-react';
import { useAuth } from './AuthContext';
import { useFrontendHost } from './frontend/frontendHostContext';
import { getInitials } from '../utils/formatting';
import { msg, t } from '../i18n';

export interface UserMenuProps {
  /** Opens the Preferences screen. */
  onOpenPreferences: () => void;
  /** Present only when the user may open the administration area. */
  onOpenAdmin?: () => void;
  /** Present where the screen has somewhere else to call home. */
  onOpenHome?: () => void;
}

/**
 * The signed-in user at the top right of a header: avatar and name, and a menu with Preferences, Administration (only
 * when allowed) and Sign out. Used by the chat header and by the page header so the account is always in the same place.
 */
export function UserMenu({ onOpenPreferences, onOpenAdmin, onOpenHome }: UserMenuProps) {
  const { profile, logout, availableTenants } = useAuth();
  const host = useFrontendHost();
  const homeLabel = host.navigation?.homeLabel ?? msg('Back to home');
  const [open, setOpen] = React.useState(false);
  // The menu is about the screen it was opened on: a route change (a browser back, a link elsewhere) closes it.
  React.useEffect(() => { setOpen(false); }, [host.path]);
  const name = profile?.displayName || profile?.userName || t('Account');

  // The company's name, never its internal code; roles in the person's language.
  const tenantName = availableTenants?.find((tenant) => tenant.tenantId === profile?.tenantId)?.displayName || profile?.tenantId;
  const identity = [tenantName === 'default' ? undefined : tenantName, profile?.roles?.map((role) => t(role)).join(' · ')].filter(Boolean).join(' · ');

  const items: MenuProps['items'] = [
    {
      key: 'identity',
      disabled: true,
      className: 'user-menu__identity-item',
      label: (
        <span className="user-menu__identity">
          <strong>{name}</strong>
          {profile?.email && <small>{profile.email}</small>}
          <small>{identity}</small>
        </span>
      ),
    },
    { type: 'divider' },
    ...(onOpenHome ? [{ key: 'home', icon: <Home size={15} />, label: t(homeLabel), onClick: onOpenHome }] : []),
    { key: 'preferences', icon: <SlidersHorizontal size={15} />, label: t('Preferences'), onClick: onOpenPreferences },
    ...(onOpenAdmin ? [{ key: 'administration', icon: <Building2 size={15} />, label: t('Administration'), onClick: onOpenAdmin }] : []),
    { type: 'divider' },
    { key: 'sign-out', icon: <LogOut size={15} />, label: t('Sign out'), onClick: () => void logout() },
  ];

  return (
    <Dropdown
      menu={{ items }}
      trigger={['click']}
      placement="bottomRight"
      open={open}
      onOpenChange={setOpen}
      classNames={{ root: 'user-menu__dropdown' }}
    >
      <button
        type="button"
        className="user-menu__trigger"
        aria-label={t('Account menu for {name}', { name })}
        aria-haspopup="menu"
        aria-expanded={open}
      >
        <span className="user-menu__avatar" aria-hidden="true">{getInitials(profile?.displayName || profile?.userName)}</span>
        <span className="user-menu__name">{name}</span>
        <ChevronDown size={14} aria-hidden="true" />
      </button>
    </Dropdown>
  );
}


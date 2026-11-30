import React from 'react';
import { Dropdown } from 'antd';
import type { MenuProps } from 'antd';
import { Building2, ChevronDown, Home, LogOut, SlidersHorizontal } from 'lucide-react';
import { useAuth } from './AuthContext';
import { getInitials } from '../utils/formatting';

export interface UserMenuProps {
  /** Opens the Preferences screen. */
  onOpenPreferences: () => void;
  /** Present only when the user may open the administration area. */
  onOpenAdmin?: () => void;
  /** Present on page layouts, where the chat is the home screen. */
  onOpenHome?: () => void;
}

/**
 * The signed-in user at the top right of a header: avatar and name, and a menu with Preferences, Administration (only
 * when allowed) and Sign out. Used by the chat header and by the page header so the account is always in the same place.
 */
export function UserMenu({ onOpenPreferences, onOpenAdmin, onOpenHome }: UserMenuProps) {
  const { profile, logout } = useAuth();
  const [open, setOpen] = React.useState(false);
  const name = profile?.displayName || profile?.userName || 'Account';

  const items: MenuProps['items'] = [
    {
      key: 'identity',
      disabled: true,
      className: 'user-menu__identity-item',
      label: (
        <span className="user-menu__identity">
          <strong>{name}</strong>
          {profile?.email && <small>{profile.email}</small>}
          <small>{[profile?.tenantId, profile?.roles?.join(' · ')].filter(Boolean).join(' · ')}</small>
        </span>
      ),
    },
    { type: 'divider' },
    ...(onOpenHome ? [{ key: 'home', icon: <Home size={15} />, label: 'Back to home', onClick: onOpenHome }] : []),
    { key: 'preferences', icon: <SlidersHorizontal size={15} />, label: 'Preferences', onClick: onOpenPreferences },
    ...(onOpenAdmin ? [{ key: 'administration', icon: <Building2 size={15} />, label: 'Administration', onClick: onOpenAdmin }] : []),
    { type: 'divider' },
    { key: 'sign-out', icon: <LogOut size={15} />, label: 'Sign out', onClick: () => void logout() },
  ];

  return (
    <Dropdown
      menu={{ items }}
      trigger={['click']}
      placement="bottomRight"
      open={open}
      onOpenChange={setOpen}
      overlayClassName="user-menu__dropdown"
    >
      <button
        type="button"
        className="user-menu__trigger"
        aria-label={`Account menu for ${name}`}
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


import React from 'react';
import { MenuOutlined } from '@ant-design/icons';
import { BADGE_CAP, badgeCount, renderNavigationIcon } from './FrontendNavigationSidebar';
import { useFrontendHost } from './frontendHostContext';
import type { RegisteredNavigationItem } from './frontendContracts';
import { t } from '../../i18n';

export interface MobileBarEntry {
  item: RegisteredNavigationItem;
  path: string;
}

/** The entries the host asked for in the phone bar (`navigation.mobileBar`) that this person can open, in the host's order. */
export function useMobileBarEntries(): MobileBarEntry[] {
  const { context, registry, navigation: options } = useFrontendHost();
  const wanted = options?.mobileBar;
  if (!registry || !wanted?.length) return [];
  const items = registry.getNavigation(context).flatMap((group) => group.items);
  return wanted.flatMap((id) => {
    const item = items.find((candidate) => candidate.id === id);
    const route = item && registry.registeredModules
      .find((module) => module.id === item.moduleId)
      ?.routes.find((candidate) => candidate.id === item.routeId);
    return item && route ? [{ item, path: route.path }] : [];
  });
}

/** The bar at the bottom of a phone screen: the entries a person uses every day, and the way to the whole menu. */
export function MobileNavigationBar({ entries, navigate, menuOpen, onOpenMenu }: {
  entries: readonly MobileBarEntry[];
  navigate: (path: string) => void;
  menuOpen: boolean;
  onOpenMenu: () => void;
}) {
  const { context, path, registry } = useFrontendHost();
  const activeRouteId = registry?.resolveNavigationRouteId(path, context);
  return (
    <nav className="frontend-app-shell__bar" aria-label={t('Main shortcuts')}>
      {entries.map(({ item, path: href }) => {
        const count = badgeCount(item, context);
        const label = t(item.label);
        return (
          <a
            key={item.routeId}
            className="frontend-app-shell__bar-entry"
            href={href}
            aria-label={count > 0 ? `${label}, ${count}` : label}
            aria-current={activeRouteId === item.routeId ? 'page' : undefined}
            onClick={(event) => {
              if (event.ctrlKey || event.metaKey || event.shiftKey || event.altKey || event.button !== 0) return;
              event.preventDefault();
              navigate(href);
            }}
          >
            {renderNavigationIcon(item)}
            <span>{label}</span>
            {count > 0 ? <span className="lari-nav-badge" aria-hidden="true">{count >= BADGE_CAP ? `${BADGE_CAP}+` : count}</span> : null}
          </a>
        );
      })}
      <button type="button" className="frontend-app-shell__bar-entry" aria-expanded={menuOpen} onClick={onOpenMenu}>
        <MenuOutlined aria-hidden />
        <span>{t('Menu')}</span>
      </button>
    </nav>
  );
}

import React, { useCallback, useEffect, useMemo, useState } from 'react';
import { Button, Image, Menu } from 'antd';
import type { MenuProps } from 'antd';
import {
  AppstoreOutlined,
  ApartmentOutlined,
  ApiOutlined,
  ArrowDownOutlined,
  ArrowLeftOutlined,
  ArrowUpOutlined,
  BarChartOutlined,
  BankOutlined,
  BellOutlined,
  BgColorsOutlined,
  BuildOutlined,
  BulbOutlined,
  CalculatorOutlined,
  CalendarOutlined,
  CheckCircleOutlined,
  CloudOutlined,
  ContactsOutlined,
  ControlOutlined,
  CreditCardOutlined,
  CustomerServiceOutlined,
  DatabaseOutlined,
  DollarOutlined,
  ExperimentOutlined,
  FileTextOutlined,
  HighlightOutlined,
  HomeOutlined,
  KeyOutlined,
  LineChartOutlined,
  MessageOutlined,
  NodeIndexOutlined,
  NotificationOutlined,
  LockOutlined,
  PictureOutlined,
  PlayCircleOutlined,
  PlaySquareOutlined,
  RobotOutlined,
  SafetyCertificateOutlined,
  SafetyOutlined,
  ScheduleOutlined,
  SendOutlined,
  SettingOutlined,
  TagsOutlined,
  TeamOutlined,
  ToolOutlined,
  UserOutlined,
  VideoCameraOutlined,
  WalletOutlined,
  WhatsAppOutlined,
  CommentOutlined,
} from '@ant-design/icons';
import logo from '../../assets/logo.svg';
import logoLight from '../../assets/logo-light.svg';
import { useOptionalLariTheme } from '../../design-system/theme/LariThemeProvider';
import { FrontendModuleRegistry } from './frontendModuleRegistry';
import type { FrontendContext, FrontendNavigationIcon, RegisteredNavigationItem } from './frontendContracts';
import { useFrontendHost } from './frontendHostContext';
import { FrontendTenantSwitcher } from './FrontendTenantSwitcher';
import { msg, t } from '../../i18n';

// Standalone rendering has no contributed modules. Production hosts always
// pass their one composed registry through FrontendHostProvider.
const EMPTY_FRONTEND_REGISTRY = new FrontendModuleRegistry();

function getNavigationSections(
  items: RegisteredNavigationItem[],
  definitions: readonly { id: string; label: string; order?: number }[]
) {
  const sections = new Map<string, RegisteredNavigationItem[]>();
  items.forEach((item) => {
    const section = item.section ?? 'general';
    const current = sections.get(section) ?? [];
    current.push(item);
    sections.set(section, current);
  });
  return Array.from(sections.entries()).sort(([left], [right]) => (
    (definitions.find((section) => section.id === left)?.order ?? 0)
    - (definitions.find((section) => section.id === right)?.order ?? 0)
  ));
}

function sectionLabelFor(
  sectionId: string,
  definitions: readonly { id: string; label: string }[]
): string {
  return definitions.find((section) => section.id === sectionId)?.label
    ?? sectionId.replace(/[-_]+/g, ' ').replace(/\b\w/g, (character) => character.toUpperCase());
}

function navigationIconFor(iconName?: FrontendNavigationIcon): React.ReactNode {
  switch (iconName) {
    case 'agent': return <RobotOutlined aria-hidden />;
    case 'api': return <ApiOutlined aria-hidden />;
    case 'app': return <AppstoreOutlined aria-hidden />;
    case 'arrow-down': return <ArrowDownOutlined aria-hidden />;
    case 'arrow-up': return <ArrowUpOutlined aria-hidden />;
    case 'bank': return <BankOutlined aria-hidden />;
    case 'bell': return <BellOutlined aria-hidden />;
    case 'build': return <BuildOutlined aria-hidden />;
    case 'bulb': return <BulbOutlined aria-hidden />;
    case 'calculator': return <CalculatorOutlined aria-hidden />;
    case 'message': return <MessageOutlined aria-hidden />;
    case 'whatsapp': return <WhatsAppOutlined aria-hidden />;
    case 'telegram': return <CommentOutlined aria-hidden />;
    case 'graph': return <NodeIndexOutlined aria-hidden />;
    case 'play': return <PlayCircleOutlined aria-hidden />;
    case 'building': return <ApartmentOutlined aria-hidden />;
    case 'calendar': return <CalendarOutlined aria-hidden />;
    case 'chart': return <BarChartOutlined aria-hidden />;
    case 'check': return <CheckCircleOutlined aria-hidden />;
    case 'cloud': return <CloudOutlined aria-hidden />;
    case 'credit-card': return <CreditCardOutlined aria-hidden />;
    case 'currency': return <DollarOutlined aria-hidden />;
    case 'database': return <DatabaseOutlined aria-hidden />;
    case 'experiment': return <ExperimentOutlined aria-hidden />;
    case 'home': return <HomeOutlined aria-hidden />;
    case 'image': return <PictureOutlined aria-hidden />;
    case 'key': return <KeyOutlined aria-hidden />;
    case 'lock': return <LockOutlined aria-hidden />;
    case 'palette': return <BgColorsOutlined aria-hidden />;
    case 'person': return <UserOutlined aria-hidden />;
    case 'safety': return <SafetyOutlined aria-hidden />;
    case 'settings': return <SettingOutlined aria-hidden />;
    case 'send': return <SendOutlined aria-hidden />;
    case 'tags': return <TagsOutlined aria-hidden />;
    case 'team': return <TeamOutlined aria-hidden />;
    case 'tool': return <ToolOutlined aria-hidden />;
    case 'video': return <VideoCameraOutlined aria-hidden />;
    case 'audio': return <CustomerServiceOutlined aria-hidden />;
    case 'production': return <PlaySquareOutlined aria-hidden />;
    case 'channel': return <NotificationOutlined aria-hidden />;
    case 'agenda': return <ScheduleOutlined aria-hidden />;
    case 'fraud': return <SafetyCertificateOutlined aria-hidden />;
    case 'finance': return <WalletOutlined aria-hidden />;
    case 'crm': return <ContactsOutlined aria-hidden />;
    case 'studio': return <HighlightOutlined aria-hidden />;
    case 'document': return <FileTextOutlined aria-hidden />;
    case 'analytics': return <LineChartOutlined aria-hidden />;
    case 'advanced-settings': return <ControlOutlined aria-hidden />;
    default: return null;
  }
}

/** From this count on the badge reads "99+". */
export const BADGE_CAP = 99;

/** The count a navigation badge shows: a whole number above zero, or 0 when the item has none (or its function throws). */
export function badgeCount(item: RegisteredNavigationItem, context: FrontendContext): number {
  if (!item.badge) return 0;
  try {
    const value = item.badge(context);
    return typeof value === 'number' && Number.isFinite(value) && value > 0 ? Math.floor(value) : 0;
  } catch {
    // A failing badge must not take the whole menu down; the entry simply shows no count.
    return 0;
  }
}

/**
 * The item's icon, hidden from assistive technology.
 *
 * An Ant Design icon renders as <span role="img" aria-label="robot">, and the accessible-name
 * computation folds that label into the *menu item's* own name: the entry for Agents announces as
 * "robot Agents", and a query for what the item is called no longer matches it. The icon is
 * decorative — the label beside it already names the destination — so it is marked aria-hidden
 * rather than left to prefix every navigation entry with the name of its glyph.
 */
export function renderNavigationIcon(item: RegisteredNavigationItem): React.ReactNode {
  const icon = navigationIconFor(item.icon);
  return React.isValidElement(icon)
    ? React.cloneElement(icon as React.ReactElement<{ 'aria-hidden'?: boolean }>, { 'aria-hidden': true })
    : icon;
}

/**
 * An explicit accessible name for a navigation entry. Ant Design renders the label inside nested
 * spans and some assistive technology exposes a menu item without a name; the attribute states the
 * name on the `menuitem` element itself (the visible text is unchanged). Group and section titles
 * are the text of their own `menuitem` and are named by it.
 */
function accessibleName(label: string) {
  return { 'aria-label': label } as Record<string, string>;
}

/** The path of the route an entry opens, or undefined when the module no longer registers it. */
function routeHref(registry: FrontendModuleRegistry, item: RegisteredNavigationItem): string | undefined {
  return registry.registeredModules
    .find((candidate) => candidate.id === item.moduleId)
    ?.routes.find((candidate) => candidate.id === item.routeId)?.path;
}

/**
 * A plain click is the menu's: the anchor's default is cancelled and the menu navigates inside the app. A click with Ctrl,
 * Cmd, Shift or Alt (or a non-primary button) belongs to the browser (new tab, new window, download), so it is left alone and
 * stopped before the menu sees it, which would otherwise also navigate the current tab.
 */
function keepModifiedClickNative(event: React.MouseEvent<HTMLAnchorElement>) {
  if (event.ctrlKey || event.metaKey || event.shiftKey || event.altKey || event.button !== 0) {
    event.stopPropagation();
    return;
  }
  event.preventDefault();
}

const NO_GROUPS: readonly string[] = [];

/** The remembered open keys: strings only, and only those that name a group (or a `group:section` of one). */
function readStoredOpenKeys(storageKey: string, groupIds: ReadonlySet<string>): string[] {
  try {
    const parsed: unknown = JSON.parse(window.localStorage.getItem(storageKey) ?? '[]');
    if (!Array.isArray(parsed)) return [];
    return parsed.filter((key): key is string => typeof key === 'string'
      && (groupIds.has(key) || (key.includes(':') && groupIds.has(key.slice(0, key.indexOf(':'))))));
  } catch {
    return [];
  }
}

function writeStoredOpenKeys(storageKey: string, keys: readonly string[]) {
  try {
    window.localStorage.setItem(storageKey, JSON.stringify(keys));
  } catch {
    // A full or blocked storage only means the menu forgets its state; it never breaks the menu.
  }
}

function sameKeys(left: readonly string[], right: readonly string[]) {
  return left.length === right.length && left.every((key, index) => key === right[index]);
}

export function FrontendNavigationSidebar({
  navigate,
  collapseInactiveGroups = true,
  persistOpenGroups,
  alwaysOpenGroups,
  homeLabel,
}: {
  navigate: (path: string) => void;
  collapseInactiveGroups?: boolean;
  /** Overrides the host's storage key; `false` turns the remembering off (the mobile drawer). */
  persistOpenGroups?: string | false;
  alwaysOpenGroups?: readonly string[];
  homeLabel?: string;
}) {
  const { context, path, registry: hostRegistry, navigation: hostOptions } = useFrontendHost();
  const storageKey = persistOpenGroups === false ? undefined : persistOpenGroups ?? hostOptions?.persistOpenGroups;
  const pinnedSource = alwaysOpenGroups ?? hostOptions?.alwaysOpenGroups ?? NO_GROUPS;
  // A host can pass a new array every render; the joined ids keep the effects below from running again for equal content.
  const pinnedKey = pinnedSource.join('\u0000');
  const pinnedGroups = useMemo(() => (pinnedKey ? pinnedKey.split('\u0000') : NO_GROUPS), [pinnedKey]);
  const homeText = homeLabel ?? hostOptions?.homeLabel ?? msg('Back to home');
  // The wordmark follows the theme; outside a provider (standalone renders) it stays the light-theme one.
  const themeMode = useOptionalLariTheme()?.mode ?? 'light';
  const registry = hostRegistry ?? EMPTY_FRONTEND_REGISTRY;
  const navigation = useMemo(() => registry.getNavigation(context), [context, registry]);
  // A detail route keeps its parent's entry selected when it declares one.
  const activeRouteId = useMemo(
    () => registry.resolveNavigationRouteId(path, context),
    [context, path, registry]
  );
  const currentRouteId = useMemo(
    () => registry.resolveRoute(path, context)?.route.id,
    [context, path, registry]
  );
  const activeGroup = useMemo(
    () => navigation.find((group) => group.items.some((item) => item.routeId === activeRouteId))?.id,
    [activeRouteId, navigation]
  );
  const activeSection = useMemo(
    () => navigation
      .flatMap((group) => group.items)
      .find((item) => item.routeId === activeRouteId)?.section,
    [activeRouteId, navigation]
  );
  const initialOpenKeys = useMemo(() => {
    const keys: string[] = [];
    navigation.forEach((group) => {
      if (!collapseInactiveGroups || group.id === activeGroup || pinnedGroups.includes(group.id)) keys.push(group.id);
      const sections = getNavigationSections(group.items, group.sections);
      sections.forEach(([section, sectionItems]) => {
        if (section === 'general' || sectionItems.length < 2) return;
        if (!collapseInactiveGroups || (group.id === activeGroup && (!activeSection || section === activeSection))) {
          keys.push(`${group.id}:${section}`);
        }
      });
    });
    if (storageKey && collapseInactiveGroups) {
      const remembered = readStoredOpenKeys(storageKey, new Set(navigation.map((group) => group.id)));
      remembered.forEach((key) => { if (!keys.includes(key)) keys.push(key); });
    }
    return keys;
  }, [activeGroup, activeSection, collapseInactiveGroups, navigation, pinnedGroups, storageKey]);
  const [openKeys, setOpenKeys] = useState<string[]>(initialOpenKeys);

  useEffect(() => {
    if (!collapseInactiveGroups) return;
    const activeNavigationGroup = navigation.find((group) => group.id === activeGroup);
    let nextOpenKeys: string[];
    if (!activeNavigationGroup || !activeSection) {
      nextOpenKeys = activeGroup ? [activeGroup] : [];
    } else {
      const activeSectionItems = getNavigationSections(activeNavigationGroup.items, activeNavigationGroup.sections)
        .find(([section]) => section === activeSection)?.[1];
      nextOpenKeys = [
        activeNavigationGroup.id,
        ...(activeSectionItems && activeSectionItems.length > 1
          ? [`${activeNavigationGroup.id}:${activeSection}`]
          : []),
      ];
    }

    // `navigation` can be recreated with equal-but-not-identical contents when an upstream
    // context object is unstable (e.g. a host recomputing it every render); setting state
    // unconditionally here would re-trigger this effect every render and loop forever.
    const existingPinned = pinnedGroups.filter((id) => navigation.some((group) => group.id === id));
    setOpenKeys((current) => {
      // With a storage key the menu keeps what the user opened and only adds the active group and section.
      const merged = storageKey ? [...current] : [];
      [...nextOpenKeys, ...existingPinned].forEach((key) => { if (!merged.includes(key)) merged.push(key); });
      return sameKeys(current, merged) ? current : merged;
    });
  }, [activeGroup, activeSection, collapseInactiveGroups, navigation, pinnedGroups, storageKey]);

  useEffect(() => {
    if (storageKey) writeStoredOpenKeys(storageKey, openKeys);
  }, [openKeys, storageKey]);

  const navigateToItem = useCallback((moduleId: string, routeId: string) => {
    const module = registry.registeredModules.find((candidate) => candidate.id === moduleId);
    const route = module?.routes.find((candidate) => candidate.id === routeId);
    if (route) navigate(route.path);
  }, [navigate, registry]);

  // The badge functions are read on every render; the joined counts make the memoised menu below notice a change.
  const badgeKey = navigation.flatMap((group) => group.items).map((item) => badgeCount(item, context)).join(',');
  const navigationItem = useCallback((item: RegisteredNavigationItem): NonNullable<MenuProps['items']>[number] => {
    const count = badgeCount(item, context);
    const content = (
      <>
        <span aria-current={currentRouteId === item.routeId ? 'page' : undefined}>{t(item.label)}</span>
        {count > 0 ? <span className="lari-nav-badge" aria-hidden="true">{count >= BADGE_CAP ? `${BADGE_CAP}+` : count}</span> : null}
      </>
    );
    const href = routeHref(registry, item);
    return {
      key: item.routeId,
      icon: renderNavigationIcon(item),
      // A real anchor, so the entry opens in a new tab, copies as a link and shows its address. The menu stays the one
      // keyboard stop (the anchor is not tabbable) and its own click handler navigates a plain click.
      label: href
        ? <a className="lari-nav-item-label lari-nav-item-link" href={href} tabIndex={-1} onClick={keepModifiedClickNative}>{content}</a>
        : <span className="lari-nav-item-label">{content}</span>,
      ...accessibleName(count > 0 ? `${t(item.label)}, ${count}` : t(item.label)),
    };
  }, [badgeKey, context, currentRouteId, registry]);

  const menuItems = useMemo<NonNullable<MenuProps['items']>>(() => navigation.flatMap((group) => {
    // A group that asks for it, and has one visible entry, shows that entry at the top level.
    if (group.leafWhenSingle && group.items.length === 1) return [navigationItem(group.items[0])];
    const sections = getNavigationSections(group.items, group.sections);
    const hasSectionedItems = group.items.some((item) => item.section);
    const children = hasSectionedItems
      ? sections.flatMap(([section, sectionItems]) => section === 'general' || sectionItems.length === 1
        ? sectionItems.map(navigationItem)
        : [{
          key: `${group.id}:${section}`,
          label: t(sectionLabelFor(section, group.sections)),
          children: sectionItems.map(navigationItem),
        }])
      : group.items.map(navigationItem);
    return [{ key: group.id, label: t(group.label), children }];
  }), [navigation, navigationItem]);

  const onMenuClick = useCallback<NonNullable<MenuProps['onClick']>>(({ key }) => {
    const item = navigation.flatMap((group) => group.items).find((candidate) => candidate.routeId === key);
    if (item) navigateToItem(item.moduleId, item.routeId);
  }, [navigateToItem, navigation]);

  const onMenuOpenChange = useCallback((nextKeys: string[]) => {
    const groupKeys = new Set<string>(navigation.map((group) => group.id));
    const wanted = nextKeys.filter((key) => groupKeys.has(key) || key.includes(':'));
    // A pinned group cannot be collapsed.
    pinnedGroups.forEach((id) => { if (groupKeys.has(id) && !wanted.includes(id)) wanted.push(id); });
    setOpenKeys(wanted);
  }, [navigation, pinnedGroups]);

  return (
    <div className="frontend-navigation-sidebar">
      <div className="frontend-navigation-sidebar__brand">
        <Image src={themeMode === 'dark' ? logo : logoLight} alt="Lari.AI" preview={false} width={132} />
      </div>
      <FrontendTenantSwitcher />
      <nav className="frontend-navigation-sidebar__nav" aria-label={t('Application navigation')}>
        <Menu
          className="lari-nav-menu"
          mode="inline"
          inlineIndent={14}
          theme="light"
          items={menuItems}
          selectedKeys={activeRouteId ? [activeRouteId] : []}
          openKeys={openKeys}
          onOpenChange={onMenuOpenChange}
          onClick={onMenuClick}
        />
      </nav>
      {!hostOptions?.hideHomeButton && (
        <div className="frontend-navigation-sidebar__footer">
          <Button
            className="frontend-navigation-sidebar__home"
            type="text"
            block
            icon={<ArrowLeftOutlined aria-hidden />}
            onClick={() => navigate('/')}
          >
            {t(homeText)}
          </Button>
        </div>
      )}
    </div>
  );
}

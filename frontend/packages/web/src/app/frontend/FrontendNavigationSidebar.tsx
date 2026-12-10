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
  CreditCardOutlined,
  DatabaseOutlined,
  DollarOutlined,
  ExperimentOutlined,
  KeyOutlined,
  MessageOutlined,
  NodeIndexOutlined,
  LockOutlined,
  PictureOutlined,
  PlayCircleOutlined,
  RobotOutlined,
  SafetyOutlined,
  SendOutlined,
  SettingOutlined,
  TagsOutlined,
  TeamOutlined,
  ToolOutlined,
  UserOutlined,
} from '@ant-design/icons';
import logo from '../../assets/logo.svg';
import logoLight from '../../assets/logo-light.svg';
import { useOptionalLariTheme } from '../../design-system/theme/LariThemeProvider';
import { FrontendModuleRegistry } from './frontendModuleRegistry';
import type { FrontendContext, FrontendNavigationIcon, RegisteredNavigationItem } from './frontendContracts';
import { useFrontendHost } from './frontendHostContext';
import { FrontendTenantSwitcher } from './FrontendTenantSwitcher';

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
    case 'agent': return <RobotOutlined />;
    case 'api': return <ApiOutlined />;
    case 'app': return <AppstoreOutlined />;
    case 'arrow-down': return <ArrowDownOutlined />;
    case 'arrow-up': return <ArrowUpOutlined />;
    case 'bank': return <BankOutlined />;
    case 'bell': return <BellOutlined />;
    case 'build': return <BuildOutlined />;
    case 'bulb': return <BulbOutlined />;
    case 'calculator': return <CalculatorOutlined />;
    case 'message': return <MessageOutlined />;
    case 'graph': return <NodeIndexOutlined />;
    case 'play': return <PlayCircleOutlined />;
    case 'building': return <ApartmentOutlined />;
    case 'calendar': return <CalendarOutlined />;
    case 'chart': return <BarChartOutlined />;
    case 'check': return <CheckCircleOutlined />;
    case 'cloud': return <CloudOutlined />;
    case 'credit-card': return <CreditCardOutlined />;
    case 'currency': return <DollarOutlined />;
    case 'database': return <DatabaseOutlined />;
    case 'experiment': return <ExperimentOutlined />;
    case 'image': return <PictureOutlined />;
    case 'key': return <KeyOutlined />;
    case 'lock': return <LockOutlined />;
    case 'palette': return <BgColorsOutlined />;
    case 'person': return <UserOutlined />;
    case 'safety': return <SafetyOutlined />;
    case 'settings': return <SettingOutlined />;
    case 'send': return <SendOutlined />;
    case 'tags': return <TagsOutlined />;
    case 'team': return <TeamOutlined />;
    case 'tool': return <ToolOutlined />;
    default: return null;
  }
}

/** From this count on the badge reads "99+". */
const BADGE_CAP = 99;

/** The count a navigation badge shows: a whole number above zero, or 0 when the item has none (or its function throws). */
function badgeCount(item: RegisteredNavigationItem, context: FrontendContext): number {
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
function renderNavigationIcon(item: RegisteredNavigationItem): React.ReactNode {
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

export function FrontendNavigationSidebar({
  navigate,
  collapseInactiveGroups = true,
}: {
  navigate: (path: string) => void;
  collapseInactiveGroups?: boolean;
}) {
  const { context, path, registry: hostRegistry } = useFrontendHost();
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
      if (!collapseInactiveGroups || group.id === activeGroup) keys.push(group.id);
      const sections = getNavigationSections(group.items, group.sections);
      sections.forEach(([section, sectionItems]) => {
        if (section === 'general' || sectionItems.length < 2) return;
        if (!collapseInactiveGroups || (group.id === activeGroup && (!activeSection || section === activeSection))) {
          keys.push(`${group.id}:${section}`);
        }
      });
    });
    return keys;
  }, [activeGroup, activeSection, collapseInactiveGroups, navigation]);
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
    setOpenKeys((current) => (
      current.length === nextOpenKeys.length && current.every((key, index) => key === nextOpenKeys[index])
        ? current
        : nextOpenKeys
    ));
  }, [activeGroup, activeSection, collapseInactiveGroups, navigation]);

  const navigateToItem = useCallback((moduleId: string, routeId: string) => {
    const module = registry.registeredModules.find((candidate) => candidate.id === moduleId);
    const route = module?.routes.find((candidate) => candidate.id === routeId);
    if (route) navigate(route.path);
  }, [navigate, registry]);

  // The badge functions are read on every render; the joined counts make the memoised menu below notice a change.
  const badgeKey = navigation.flatMap((group) => group.items).map((item) => badgeCount(item, context)).join(',');
  const navigationItem = useCallback((item: RegisteredNavigationItem): NonNullable<MenuProps['items']>[number] => {
    const count = badgeCount(item, context);
    return {
      key: item.routeId,
      icon: renderNavigationIcon(item),
      label: (
        <span className="lari-nav-item-label">
          <span aria-current={currentRouteId === item.routeId ? 'page' : undefined}>{item.label}</span>
          {count > 0 ? <span className="lari-nav-badge" aria-hidden="true">{count >= BADGE_CAP ? `${BADGE_CAP}+` : count}</span> : null}
        </span>
      ),
      ...accessibleName(count > 0 ? `${item.label}, ${count}` : item.label),
    };
  }, [badgeKey, context, currentRouteId]);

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
          label: sectionLabelFor(section, group.sections),
          children: sectionItems.map(navigationItem),
        }])
      : group.items.map(navigationItem);
    return [{ key: group.id, label: group.label, children }];
  }), [navigation, navigationItem]);

  const onMenuClick = useCallback<NonNullable<MenuProps['onClick']>>(({ key }) => {
    const item = navigation.flatMap((group) => group.items).find((candidate) => candidate.routeId === key);
    if (item) navigateToItem(item.moduleId, item.routeId);
  }, [navigateToItem, navigation]);

  const onMenuOpenChange = useCallback((nextKeys: string[]) => {
    const groupKeys = new Set<string>(navigation.map((group) => group.id));
    setOpenKeys(nextKeys.filter((key) => groupKeys.has(key) || key.includes(':')));
  }, [navigation]);

  return (
    <div className="frontend-navigation-sidebar">
      <div className="frontend-navigation-sidebar__brand">
        <Image src={themeMode === 'dark' ? logo : logoLight} alt="Lari.AI" preview={false} width={132} />
      </div>
      <FrontendTenantSwitcher />
      <nav className="frontend-navigation-sidebar__nav" aria-label="Application navigation">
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
      <div className="frontend-navigation-sidebar__footer">
        <Button
          className="frontend-navigation-sidebar__home"
          type="text"
          block
          icon={<ArrowLeftOutlined aria-hidden />}
          onClick={() => navigate('/')}
        >
          Back to home
        </Button>
      </div>
    </div>
  );
}

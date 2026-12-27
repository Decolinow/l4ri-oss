import React, { useState } from 'react';
import { Breadcrumb, Button, Dropdown, Typography } from 'antd';
import { ArrowLeftOutlined, InfoCircleOutlined, MoreOutlined } from '@ant-design/icons';
import { t } from '../../i18n';
import './LariPageHeader.css';

const { Text, Title } = Typography;

export interface LariPageHeaderBreadcrumbItem {
  label: string;
  /** Destination for an ancestor. Omit it for the current page and for non-navigable groups. */
  path?: string;
  /** Overrides the default navigation of an item that has a path (or makes a path-less item clickable). */
  onClick?: () => void;
}

export interface LariPageHeaderBack {
  label: React.ReactNode;
  onClick: () => void;
}

export interface LariPageHeaderMenuAction {
  key: string;
  label: string;
  onClick: () => void;
  icon?: React.ReactNode;
  disabled?: boolean;
  danger?: boolean;
}

export interface LariPageHeaderProps {
  /** Optional small line above the title. Breadcrumbs are the preferred way to show location. */
  eyebrow?: React.ReactNode;
  /** Rendered as the page's only level-one heading. */
  title: React.ReactNode;
  subtitle?: React.ReactNode;
  /**
   * Hides the subtitle without the caller dropping it. A host that already names the product or the workspace in its own chrome
   * sets it so the line under the title does not say the same thing twice.
   */
  hideSubtitle?: boolean;
  /** The ancestors of this page followed by the page itself (the last item is the current page). */
  breadcrumb?: readonly LariPageHeaderBreadcrumbItem[];
  /** Called with `path` when a breadcrumb link is activated; pass the host's `navigate`. */
  onNavigate?: (path: string) => void;
  /** A single return control for pages reached from a list or another workspace. */
  back?: LariPageHeaderBack;
  status?: React.ReactNode;
  /** Secondary actions. */
  extra?: React.ReactNode;
  /** Occasional actions, folded behind one "More actions" button so the primary action stays obvious. */
  menuActions?: readonly LariPageHeaderMenuAction[];
  /**
   * The one primary action of the page; always rendered last, at the top right. Below 576 px it stays beside the title at its own
   * width, with the "More actions" icon and the status tag; the secondary actions take the row under the title.
   */
  primaryAction?: React.ReactNode;
  /** A tab strip rendered under the title row. */
  tabs?: React.ReactNode;
  className?: string;
}

function isModifiedClick(event: React.MouseEvent): boolean {
  return event.metaKey || event.ctrlKey || event.shiftKey || event.altKey || event.button !== 0;
}

/** Consistent page hierarchy for admin and business vertical screens. */
export function LariPageHeader({
  eyebrow,
  title,
  subtitle,
  hideSubtitle = false,
  breadcrumb,
  onNavigate,
  back,
  status,
  extra,
  menuActions,
  primaryAction,
  tabs,
  className,
}: LariPageHeaderProps) {
  const rootClass = ['lari-page-header', className].filter(Boolean).join(' ');
  const hasMenu = Boolean(menuActions && menuActions.length > 0);
  const hasActions = Boolean(status || extra || primaryAction || hasMenu);
  // A phone keeps the header to the title and its main action: the description sits behind an information icon beside the title.
  const [subtitleOpen, setSubtitleOpen] = useState(false);
  const showsSubtitle = Boolean(subtitle) && !hideSubtitle;

  // A phone shows a long trail as one "‹ level above" link: the nearest ancestor that leads somewhere. A back control
  // already is that way up, so the trail is then left out there.
  const isLongTrail = (breadcrumb?.length ?? 0) > 2;
  const upIndex = isLongTrail && !back
    ? breadcrumb!.slice(0, -1).reduce((found, item, index) => (item.path !== undefined || item.onClick ? index : found), -1)
    : -1;
  const breadcrumbClass = [
    'lari-page-header__breadcrumb',
    !isLongTrail || back ? 'lari-page-header__breadcrumb--short' : '',
    upIndex >= 0 ? 'lari-page-header__breadcrumb--up' : '',
  ].filter(Boolean).join(' ');

  const breadcrumbItems = breadcrumb?.map((item, index) => {
    const isCurrent = index === breadcrumb.length - 1;
    if (isCurrent) {
      return { key: `${index}-${item.label}`, title: <span aria-current="page">{item.label}</span> };
    }
    if (item.path === undefined && !item.onClick) {
      return { key: `${index}-${item.label}`, title: <span>{item.label}</span> };
    }
    return {
      key: `${index}-${item.label}`,
      title: (
        <a
          className={index === upIndex ? 'lari-page-header__up' : undefined}
          href={item.path ?? '#'}
          onClick={(event) => {
            if (item.path !== undefined && isModifiedClick(event)) return;
            if (item.onClick) {
              event.preventDefault();
              item.onClick();
            } else if (item.path !== undefined && onNavigate) {
              event.preventDefault();
              onNavigate(item.path);
            } else if (item.path === undefined) {
              event.preventDefault();
            }
          }}
        >
          {item.label}
        </a>
      ),
    };
  });

  return (
    <div className={rootClass}>
      {/* A single step only repeats the title. */}
      {breadcrumbItems && breadcrumbItems.length > 1 && (
        <Breadcrumb
          // "Module / Page" only repeats the menu and the title, so a phone leaves it out.
          className={breadcrumbClass}
          aria-label={t('Breadcrumb')}
          items={breadcrumbItems}
        />
      )}
      {back && (
        <Button
          className="lari-page-header__back"
          type="text"
          size="small"
          icon={<ArrowLeftOutlined aria-hidden />}
          onClick={back.onClick}
        >
          {back.label}
        </Button>
      )}
      <div className="lari-page-header__row">
        <div className="lari-page-header__heading">
          {eyebrow && <Text type="secondary" className="lari-page-header__eyebrow">{eyebrow}</Text>}
          <div className="lari-page-header__title-line">
            <Title level={1} className="lari-page-header__title">{title}</Title>
            {showsSubtitle && (
              <Button
                className="lari-page-header__more"
                type="text"
                icon={<InfoCircleOutlined aria-hidden />}
                aria-label={t('About this page')}
                aria-expanded={subtitleOpen}
                onClick={() => setSubtitleOpen((open) => !open)}
              />
            )}
          </div>
          {showsSubtitle && (
            <Text type="secondary" className={subtitleOpen ? 'lari-page-header__subtitle lari-page-header__subtitle--open' : 'lari-page-header__subtitle'}>{subtitle}</Text>
          )}
        </div>
        {hasActions && (
          <div className="lari-page-header__actions">
            {status}
            {extra}
            {hasMenu && (
              <Dropdown
                trigger={['click']}
                menu={{ items: menuActions!.map(({ onClick, ...item }) => ({ ...item, onClick })) }}
              >
                <Button icon={<MoreOutlined aria-hidden />} aria-label={t('More actions')} />
              </Dropdown>
            )}
            {primaryAction ? <span className="lari-page-header__primary">{primaryAction}</span> : null}
          </div>
        )}
      </div>
      {tabs && <div className="lari-page-header__tabs">{tabs}</div>}
    </div>
  );
}

export interface LariPageContainerProps {
  children?: React.ReactNode;
  className?: string;
}

/**
 * Centres page content at the shared maximum width (`--lari-content-max`) with the shared page
 * padding. The application shell applies the same rules to its content area, so this wrapper is for
 * pages rendered outside the shell.
 */
export function LariPageContainer({ children, className }: LariPageContainerProps) {
  return <div className={['lari-page-container', className].filter(Boolean).join(' ')}>{children}</div>;
}

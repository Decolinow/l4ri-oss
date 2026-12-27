import React, { ReactNode, useEffect, useRef, useState } from 'react';
import { Button, Dropdown, Tabs } from 'antd';
import { DownOutlined, LeftOutlined, RightOutlined } from '@ant-design/icons';
import { useMediaQuery } from '../../hooks/useMediaQuery';
import './LariTabs.css';
import { t } from '../../i18n';

/** The window width up to which the tab strip may be replaced by a menu (the 575 px breakpoint of LariTabs.css). */
const PHONE_QUERY = '(max-width: 575px)';

export interface LariTabItem {
  id: string;
  label: string;
  icon?: ReactNode;
  count?: number;
  /**
   * The content of the tab's panel. When the tabs carry content, antd renders the one open panel, linked to its tab
   * (`aria-controls` / `aria-labelledby`), and removes the others. Without content the caller shows the panel itself.
   */
  children?: ReactNode;
}

export interface LariTabsProps {
  tabs: LariTabItem[];
  activeId: string;
  onChange: (id: string) => void;
  /** The accessible name of the tab list. */
  ariaLabel?: string;
  className?: string;
  /**
   * Keep a panel mounted (hidden) once it has been opened, instead of unmounting it when another tab is chosen, so state
   * that lives inside a panel (a table's search and sort, a form) survives a switch. Only meaningful with panel content.
   */
  keepMounted?: boolean;
  /**
   * `primary` is the tab bar of a page or section (underlined). `secondary` is the bar of a tab group that sits inside the
   * panel of another tab: compact, with a filled pill for the open tab and no rule of its own, so the two bars never stack
   * two lines. Use `secondary` for every tab bar that is shown under another tab bar.
   */
  level?: 'primary' | 'secondary';
  /** Content shown at the end of the tab bar (for example a button that belongs to the whole group). */
  extra?: ReactNode;
}

/** Shared tab navigation backed by antd, retaining the legacy LARI contract. */
export function LariTabs({ tabs, activeId, onChange, ariaLabel = t('Section navigation'), className, keepMounted = false, level = 'primary', extra }: LariTabsProps) {
  const root = useRef<HTMLDivElement>(null);
  const hasPanels = tabs.some((tab) => tab.children !== undefined);
  const isPhone = useMediaQuery(PHONE_QUERY);
  const [needsPhoneMenu, setNeedsPhoneMenu] = useState(false);
  const [cue, setCue] = useState<{ start: boolean; end: boolean }>({ start: false, end: false });

  // antd names the wrapper, not the element with role="tablist", so the name is put on the tab list itself.
  // Its own "more" button holds only an ellipsis icon, so it gets a name here too.
  useEffect(() => {
    root.current?.querySelector('[role="tablist"]')?.setAttribute('aria-label', ariaLabel);
    root.current?.querySelector('.ant-tabs-nav-more')?.setAttribute('aria-label', t('More tabs'));
  });

  // Whether the tabs are wider than the bar. Below 576 px a named "All sections" menu is offered then, whatever the user agent:
  // antd draws its own "more" button only for a desktop one, and that button is a lone ellipsis.
  useEffect(() => {
    const wrap = root.current?.querySelector<HTMLElement>('.ant-tabs-nav-wrap');
    const list = root.current?.querySelector<HTMLElement>('.ant-tabs-nav-list');
    if (!wrap || !list) return undefined;
    const measure = () => {
      const hasMore = Boolean(root.current?.querySelector('.ant-tabs-nav-more'));
      // Below the phone breakpoint antd's own "more" button is hidden (LariTabs.css), so the menu is the one way there.
      setNeedsPhoneMenu(list.offsetWidth > wrap.offsetWidth + 1);
      // antd marks the wrap with a "ping" class on each side that has tabs scrolled out of view. Where antd offers no "more"
      // menu, those tabs are reachable only by scrolling, so the bar shows a visible, focusable cue on that side.
      const next = {
        start: (!hasMore || isPhone) && wrap.classList.contains('ant-tabs-nav-wrap-ping-left'),
        end: (!hasMore || isPhone) && wrap.classList.contains('ant-tabs-nav-wrap-ping-right'),
      };
      setCue((previous) => (previous.start === next.start && previous.end === next.end ? previous : next));
    };
    measure();
    // antd learns the user agent after its first render and then drops its "more" button, so the bar is measured again
    // whenever its markup changes, besides when its size does.
    const mutations = typeof MutationObserver === 'undefined' ? undefined : new MutationObserver(measure);
    mutations?.observe(root.current as HTMLElement, { childList: true, subtree: true, attributes: true, attributeFilter: ['class'] });
    const sizes = typeof ResizeObserver === 'undefined' ? undefined : new ResizeObserver(measure);
    sizes?.observe(wrap);
    sizes?.observe(list);
    return () => {
      mutations?.disconnect();
      sizes?.disconnect();
    };
  }, [tabs.length, isPhone]);

  // Moves the focus to the nearest tab that is cut off on that side; antd scrolls a focused tab into view.
  const revealTab = (side: 'start' | 'end') => {
    const wrap = root.current?.querySelector<HTMLElement>('.ant-tabs-nav-wrap');
    if (!wrap) return;
    const edge = wrap.getBoundingClientRect();
    const buttons = Array.from(root.current?.querySelectorAll<HTMLElement>('.ant-tabs-tab .ant-tabs-tab-btn') ?? []);
    const cut = buttons.filter((button) => {
      const box = button.getBoundingClientRect();
      return side === 'end' ? box.right > edge.right + 1 : box.left < edge.left - 1;
    });
    (side === 'end' ? cut[0] : cut[cut.length - 1])?.focus();
  };

  const phoneMenu = isPhone && needsPhoneMenu ? (
    <Dropdown
      trigger={['click']}
      menu={{
        selectable: true,
        selectedKeys: [activeId],
        items: tabs.map((tab) => ({
          key: tab.id,
          label: tab.count != null ? `${tab.label} (${tab.count})` : tab.label,
          icon: tab.icon,
        })),
        onClick: ({ key }) => onChange(key),
      }}
    >
      <Button className="lari-tabs-phone-menu" aria-haspopup="menu">
        {/* The button says where the person is; the menu it opens is named for assistive technology. */}
        {tabs.find((tab) => tab.id === activeId)?.label ?? t('All sections')} <span className="sr-only">{t('All sections')}</span> <DownOutlined aria-hidden />
      </Button>
    </Dropdown>
  ) : null;
  const barExtra = phoneMenu ? <>{extra}{phoneMenu}</> : extra;

  return (
    <div ref={root} className={`lari-tabs-root lari-tabs-root--${level}${hasPanels ? '' : ' lari-tabs-root--bar'}`}>
      <Tabs
        className={className}
        tabBarExtraContent={barExtra}
        activeKey={activeId}
        onChange={onChange}
        destroyOnHidden={hasPanels && !keepMounted}
        items={tabs.map((tab) => ({
          key: tab.id,
          // The icon goes through antd's own slot so it gets the same gap as every other tab strip.
          icon: tab.icon,
          label: (
            <span>
              {tab.label}
              {tab.count != null && <span> ({tab.count})</span>}
            </span>
          ),
          children: tab.children,
        }))}
      />
      {cue.start ? (
        <button type="button" className="lari-tabs-scroll-cue lari-tabs-scroll-cue--start" aria-label={t('Show earlier tabs')} onClick={() => revealTab('start')}>
          <LeftOutlined aria-hidden />
        </button>
      ) : null}
      {cue.end ? (
        <button type="button" className="lari-tabs-scroll-cue lari-tabs-scroll-cue--end" aria-label={t('Show more tabs')} onClick={() => revealTab('end')}>
          <RightOutlined aria-hidden />
        </button>
      ) : null}
    </div>
  );
}

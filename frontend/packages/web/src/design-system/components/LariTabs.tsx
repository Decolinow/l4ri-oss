import React, { ReactNode, useEffect, useRef } from 'react';
import { Tabs } from 'antd';
import './LariTabs.css';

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
export function LariTabs({ tabs, activeId, onChange, ariaLabel = 'Section navigation', className, keepMounted = false, level = 'primary', extra }: LariTabsProps) {
  const root = useRef<HTMLDivElement>(null);
  const hasPanels = tabs.some((tab) => tab.children !== undefined);

  // antd names the wrapper, not the element with role="tablist", so the name is put on the tab list itself.
  useEffect(() => {
    root.current?.querySelector('[role="tablist"]')?.setAttribute('aria-label', ariaLabel);
  });

  return (
    <div ref={root} className={`lari-tabs-root lari-tabs-root--${level}${hasPanels ? '' : ' lari-tabs-root--bar'}`}>
      <Tabs
        className={className}
        tabBarExtraContent={extra}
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
    </div>
  );
}

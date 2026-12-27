import { ReactNode } from 'react';
import { Button, Empty, Flex, Typography } from 'antd';

export interface LariEmptyStateAction {
  label: string;
  /** Renders a button. */
  onClick?: () => void;
  /** Renders a link-styled button that navigates to this address. */
  href?: string;
  /** Only read in `actions`: the first action is primary by default; pass `false` to make it a plain button. */
  primary?: boolean;
}

export interface LariEmptyStateProps {
  /** Free-form content shown as the description. */
  children?: ReactNode;
  /** Short heading, shown above the description. */
  title?: ReactNode;
  /** Explanation of what the area is for and how to fill it. */
  description?: ReactNode;
  /** One next step: a button (`onClick`) or a link (`href`). */
  action?: LariEmptyStateAction;
  /**
   * Up to two next steps for the first use of a list (the first is the primary button unless it sets `primary: false`).
   * Takes the place of `action` when both are given.
   */
  actions?: readonly LariEmptyStateAction[];
  className?: string;
}

/** Wraps antd Empty; `children` maps to Empty's description slot,
 * matching EmptyState's original free-form-content API. */
export function LariEmptyState({ children, title, description, action, actions, className }: LariEmptyStateProps) {
  const hasStructure = title !== undefined || description !== undefined;
  const descriptionNode = hasStructure ? (
    <>
      {title !== undefined ? <Typography.Text strong className="lari-u-display-block">{title}</Typography.Text> : null}
      {description !== undefined ? <div className="lari-empty-state__text">{description}</div> : null}
      {children !== undefined ? <div className="lari-empty-state__text">{children}</div> : null}
    </>
  ) : (children === undefined ? undefined : <div className="lari-empty-state__text">{children}</div>);

  return (
    <Empty
      className={className}
      image={Empty.PRESENTED_IMAGE_SIMPLE}
      description={descriptionNode}
    >
      {actions && actions.length > 0 ? (
        <Flex gap={8} wrap justify="center">
          {actions.slice(0, 2).map((item, index) => (
            <Button
              key={item.label}
              type={(item.primary ?? index === 0) ? 'primary' : 'default'}
              href={item.href}
              onClick={item.href ? undefined : item.onClick}
            >
              {item.label}
            </Button>
          ))}
        </Flex>
      ) : action ? (
        action.href ? (
          <Button type="primary" href={action.href}>{action.label}</Button>
        ) : (
          <Button type="primary" onClick={action.onClick}>{action.label}</Button>
        )
      ) : null}
    </Empty>
  );
}

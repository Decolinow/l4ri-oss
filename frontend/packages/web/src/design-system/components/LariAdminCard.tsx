import { Card, Space, Typography } from 'antd';
import type { CardProps } from 'antd';
import { ReactNode } from 'react';

export interface LariAdminCardProps {
  eyebrow?: ReactNode;
  title?: ReactNode;
  description?: ReactNode;
  actions?: ReactNode;
  children?: ReactNode;
  className?: string;
  size?: CardProps['size'];
}

/**
 * Thin antd Card wrapper for the recurring admin/business-module section
 * pattern (eyebrow + title + description, optional header actions),
 * replacing the legacy .admin-card / .admin-card__heading markup.
 */
export function LariAdminCard({ eyebrow, title, description, actions, children, className, size }: LariAdminCardProps) {
  const hasHeading = Boolean(eyebrow || title);
  return (
    <Card
      size={size}
      className={className}
      title={hasHeading ? (
        <Space orientation="vertical" size={0} className="lari-u-padding-6px-0">
          {eyebrow && <Typography.Text type="secondary" className="lari-admin-card__eyebrow">{eyebrow}</Typography.Text>}
          {title && <Typography.Title level={5} className="lari-u-margin-0">{title}</Typography.Title>}
        </Space>
      ) : undefined}
      extra={actions}
    >
      {description && (
        <Typography.Paragraph
          type="secondary"
          className={`lari-admin-card__description${children ? ' lari-admin-card__description--with-children' : ''}`}
        >
          {description}
        </Typography.Paragraph>
      )}
      {children}
    </Card>
  );
}

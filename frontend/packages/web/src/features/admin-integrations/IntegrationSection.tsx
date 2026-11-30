import React, { ReactNode } from 'react';
import { Typography } from 'antd';

/**
 * A titled group of an integration dialog (Parameters, Authentication, Headers, Environment variables, Discovered tools):
 * one icon from the registry, a title, a one-line explanation and, at the end of the heading, the controls that belong to the
 * whole group (a button, a status). Every dialog of the area uses it, so the groups look the same.
 */
export function IntegrationSection({
  icon,
  title,
  subtitle,
  extra,
  className,
  children,
}: {
  icon: ReactNode;
  title: string;
  subtitle?: ReactNode;
  extra?: ReactNode;
  className?: string;
  children?: ReactNode;
}) {
  return (
    <section className={['lari-integration-section', className].filter(Boolean).join(' ')} aria-label={title}>
      <header className="lari-integration-section__heading">
        <span className="lari-integration-section__icon" aria-hidden="true">{icon}</span>
        <div className="lari-integration-section__text">
          <Typography.Text strong>{title}</Typography.Text>
          {subtitle ? <Typography.Text type="secondary" className="lari-integration-section__subtitle">{subtitle}</Typography.Text> : null}
        </div>
        {extra ? <div className="lari-integration-section__extra">{extra}</div> : null}
      </header>
      {children}
    </section>
  );
}

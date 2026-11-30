import React from 'react';
import { Button, Result } from 'antd';
import { LariPageHeader } from '../design-system/layouts';

export interface NotFoundScreenProps {
  /** The URL path that did not match any registered route. */
  path: string;
  navigate: (path: string) => void;
}

/** Shown by the application shell when the URL matches no registered route. */
export function NotFoundScreen({ path, navigate }: NotFoundScreenProps) {
  return (
    <>
      <LariPageHeader
        title="Page not found"
        subtitle={<>There is nothing at <code>{path}</code>.</>}
        primaryAction={<Button type="primary" onClick={() => navigate('/')}>Back to chat</Button>}
      />
      <Result status="404" subTitle="Check the address, or use the navigation to find what you were looking for." />
    </>
  );
}

export default NotFoundScreen;

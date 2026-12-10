import React from 'react';
import { Button, Result } from 'antd';
import { LariPageHeader } from '../design-system/layouts';
import { useFrontendHost } from './frontend/frontendHostContext';

export interface NotFoundScreenProps {
  /** The URL path that did not match any registered route. */
  path: string;
  navigate: (path: string) => void;
}

/** Shown by the application shell when the URL matches no registered route. */
export function NotFoundScreen({ path, navigate }: NotFoundScreenProps) {
  // With a landing route chosen by the host the root address is that route, not the chat.
  const homeLabel = useFrontendHost().homePath ? 'Back to home' : 'Back to chat';
  return (
    <>
      <LariPageHeader
        title="Page not found"
        subtitle={<>There is nothing at <code>{path}</code>.</>}
        primaryAction={<Button type="primary" onClick={() => navigate('/')}>{homeLabel}</Button>}
      />
      <Result status="404" subTitle="Check the address, or use the navigation to find what you were looking for." />
    </>
  );
}

export default NotFoundScreen;

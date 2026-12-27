import React from 'react';
import { Button, Flex, Result } from 'antd';
import { dismissSplash } from './splash';
import { t } from '../i18n';

interface ErrorBoundaryProps {
  children: React.ReactNode;
}

interface ErrorBoundaryState {
  error: Error | null;
}

/**
 * Top-level fallback so an uncaught render exception anywhere in the tree
 * shows a recoverable message instead of unmounting to a blank screen (or,
 * in a production build, whatever raw error React itself surfaces).
 */
export default class ErrorBoundary extends React.Component<
  ErrorBoundaryProps,
  ErrorBoundaryState
> {
  constructor(props: ErrorBoundaryProps) {
    super(props);
    this.state = { error: null };
  }

  static getDerivedStateFromError(error: Error): ErrorBoundaryState {
    return { error };
  }

  componentDidCatch(error: Error, info: React.ErrorInfo) {
    console.error('Unhandled error in Lari.AI web chat:', error, info.componentStack);
    dismissSplash();
  }

  private handleReload = () => {
    window.location.reload();
  };

  render() {
    if (this.state.error) {
      return (
        <Flex justify="center" align="center" role="alert">
          <Result
            status="error"
            title={t('Something went wrong')}
            subTitle={t('An unexpected error occurred in the interface. You can try reloading the page; if the problem persists, contact your administrator.')}
            extra={<Button type="primary" onClick={this.handleReload}>{t('Reload')}</Button>}
          />
        </Flex>
      );
    }

    return this.props.children;
  }
}

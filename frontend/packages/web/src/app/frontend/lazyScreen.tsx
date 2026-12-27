import React, { Suspense } from 'react';
import { LariErrorState } from '../../design-system/components/LariErrorState';
import { LariPageSkeleton } from '../../design-system/components/LariPageSkeleton';
import { t } from '../../i18n';

/** What a screen shows while its code is still downloading: the page shape, never a blank page. */
export function ScreenSkeleton() {
  return <LariPageSkeleton label={t('Loading')} />;
}

/**
 * A page whose code could not be downloaded (a deploy removed the file an open tab still points at, or the network dropped) is
 * a recoverable state: say so and offer a reload instead of leaving a blank page.
 */
export class ScreenLoadBoundary extends React.Component<{ children: React.ReactNode }, { failed: boolean }> {
  state = { failed: false };

  static getDerivedStateFromError() {
    return { failed: true };
  }

  render() {
    if (!this.state.failed) return this.props.children;
    return (
      <LariErrorState
        message={t('This page could not be loaded')}
        description={t('The console may have been updated while this tab was open, or the connection dropped. Reload to get the latest version.')}
        retryLabel={t('Reload')}
        retry={() => window.location.reload()}
      />
    );
  }
}

/**
 * A screen loaded on demand: the route stays declared in the module, the screen code is a separate file downloaded the first
 * time the route opens (a skeleton shows meanwhile). `name` is the export to use (`default` included).
 */
export function lazyScreen<M extends object, K extends keyof M & string>(
  loader: () => Promise<M>,
  name: K,
): M[K] extends React.ComponentType<infer P> ? React.ComponentType<P> : never {
  const Lazy = React.lazy(() => loader().then((module) => ({ default: module[name] as React.ComponentType<any> })));
  function LazyScreen(props: Record<string, unknown>) {
    return (
      <ScreenLoadBoundary>
        <Suspense fallback={<ScreenSkeleton />}>
          <Lazy {...props} />
        </Suspense>
      </ScreenLoadBoundary>
    );
  }
  LazyScreen.displayName = `Lazy(${name})`;
  return LazyScreen as never;
}

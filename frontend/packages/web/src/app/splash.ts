import { useEffect } from 'react';

declare global {
  interface Window {
    /** Installed by the pre-React splash of the host page (apps/oss-web/index.html); absent in other hosts and in tests. */
    __lariSplashDone?: () => void;
  }
}

/** Tells the host page's splash that the app has something meaningful to show. Safe to call any number of times. */
export function dismissSplash(): void {
  try {
    window.__lariSplashDone?.();
  } catch {
    // The splash is decoration; it must never break the app.
  }
}

/** Dismisses the splash once `ready` is true (the splash itself enforces its minimum display time and fades out). */
export function useSplashDismissal(ready: boolean): void {
  useEffect(() => {
    if (ready) dismissSplash();
  }, [ready]);
}

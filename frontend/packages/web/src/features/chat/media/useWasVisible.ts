import { RefObject, useEffect, useState } from 'react';

/** How far outside the viewport an element still counts as about to be seen, so the access is ready when it scrolls in. */
const PRELOAD_MARGIN = '300px';

/**
 * True once the element has been near the viewport. It never goes back to false, so a viewer that scrolls out of sight keeps its access.
 * Without `IntersectionObserver` (old browsers, tests) the element counts as visible at once.
 */
export function useWasVisible(ref: RefObject<Element | null>): boolean {
  const [visible, setVisible] = useState(() => typeof IntersectionObserver === 'undefined');
  useEffect(() => {
    if (visible) return undefined;
    const element = ref.current;
    if (!element) return undefined;
    const observer = new IntersectionObserver(
      (entries) => {
        if (entries.some((entry) => entry.isIntersecting)) {
          setVisible(true);
          observer.disconnect();
        }
      },
      { rootMargin: PRELOAD_MARGIN },
    );
    observer.observe(element);
    return () => observer.disconnect();
  }, [ref, visible]);
  return visible;
}

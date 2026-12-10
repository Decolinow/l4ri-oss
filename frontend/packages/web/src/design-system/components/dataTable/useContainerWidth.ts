import { RefObject, useLayoutEffect, useState } from 'react';

/** Width assumed where nothing can be measured (a server render, jsdom): the 1280 px window of the design budget. */
export const FALLBACK_CONTAINER_WIDTH = 1280;

/**
 * The width of the element in `ref`, kept current with a `ResizeObserver`. The layouts follow the width of their own container,
 * not of the window, because lists live in nested columns (a side column, a tab, a card). `override` forces a width (tests,
 * documentation); where nothing is measurable the fallback applies.
 */
export function useContainerWidth(ref: RefObject<HTMLElement | null>, override?: number): number {
  const [measured, setMeasured] = useState<number | null>(null);

  useLayoutEffect(() => {
    if (override !== undefined) return undefined;
    const element = ref.current;
    if (!element) return undefined;
    const read = () => {
      const width = Math.round(element.getBoundingClientRect().width);
      setMeasured(width > 0 ? width : null);
    };
    read();
    if (typeof ResizeObserver === 'undefined') return undefined;
    const observer = new ResizeObserver(read);
    observer.observe(element);
    return () => observer.disconnect();
  }, [override, ref]);

  return override ?? measured ?? FALLBACK_CONTAINER_WIDTH;
}

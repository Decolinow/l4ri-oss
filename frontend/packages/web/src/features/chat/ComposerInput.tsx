import React, { forwardRef, useCallback, useEffect, useImperativeHandle, useLayoutEffect, useRef } from 'react';
import type { KeyboardEvent, TextareaHTMLAttributes } from 'react';

/** A value this long is not measured on every change: it is simply given the tallest height, so a large paste cannot stall the page. */
const UNMEASURED_CHARACTERS = 20_000;
const FALLBACK_LINE_HEIGHT = 20;

export interface ComposerInputProps
  extends Omit<TextareaHTMLAttributes<HTMLTextAreaElement>, 'value' | 'onChange' | 'rows'> {
  value: string;
  onValueChange: (value: string) => void;
  /** Called on Enter without Shift (or on Ctrl/Cmd + Enter in `modifier` mode), never while an input method (IME) is composing text. */
  onSubmit: () => void;
  /** `enter` (default): Enter sends and Shift+Enter inserts a line. `modifier`: Ctrl or Cmd + Enter sends and Enter inserts a line. */
  sendMode?: 'enter' | 'modifier';
  minRows?: number;
  maxRows?: number;
}

const pixels = (value: string): number => {
  const parsed = Number.parseFloat(value);
  return Number.isFinite(parsed) ? parsed : 0;
};

/**
 * The text area of the chat composer: a native `textarea` that grows with its text from `minRows` to `maxRows` lines and then
 * scrolls. Enter sends and Shift+Enter inserts a line break; an Enter that confirms an input-method composition (Japanese,
 * Chinese, Korean, accents) never sends.
 */
export const ComposerInput = forwardRef<HTMLTextAreaElement, ComposerInputProps>(function ComposerInput(
  { value, onValueChange, onSubmit, sendMode = 'enter', minRows = 2, maxRows = 10, className, onKeyDown, onPaste, ...rest },
  forwardedRef,
) {
  const ref = useRef<HTMLTextAreaElement | null>(null);
  useImperativeHandle(forwardedRef, () => ref.current as HTMLTextAreaElement);
  const composing = useRef(false);

  const resize = useCallback(() => {
    const element = ref.current;
    if (!element) return;
    const computed = window.getComputedStyle(element);
    const lineHeight = pixels(computed.lineHeight) || FALLBACK_LINE_HEIGHT;
    const padding = pixels(computed.paddingTop) + pixels(computed.paddingBottom);
    const minHeight = lineHeight * minRows + padding;
    const maxHeight = lineHeight * maxRows + padding;
    if (element.value.length > UNMEASURED_CHARACTERS) {
      element.style.height = `${maxHeight}px`;
      element.style.overflowY = 'auto';
      return;
    }
    element.style.height = 'auto';
    const contentHeight = element.scrollHeight;
    element.style.height = `${Math.min(maxHeight, Math.max(minHeight, contentHeight))}px`;
    element.style.overflowY = contentHeight > maxHeight ? 'auto' : 'hidden';
  }, [minRows, maxRows]);

  useLayoutEffect(resize, [value, resize]);
  useEffect(() => {
    // A narrower or wider window re-wraps the text, which changes its height.
    window.addEventListener('resize', resize);
    return () => window.removeEventListener('resize', resize);
  }, [resize]);

  const handleKeyDown = (event: KeyboardEvent<HTMLTextAreaElement>) => {
    onKeyDown?.(event);
    if (event.defaultPrevented || event.key !== 'Enter') return;
    // In modifier mode only Ctrl or Cmd + Enter sends; a plain Enter is left to insert a line.
    if (sendMode === 'modifier' ? !(event.ctrlKey || event.metaKey) : event.shiftKey) return;
    // keyCode 229 is how browsers report a key handled by an input method, including the Enter that ends a composition.
    if (composing.current || event.nativeEvent.isComposing || event.keyCode === 229) return;
    event.preventDefault();
    onSubmit();
  };

  return (
    <textarea
      {...rest}
      ref={ref}
      className={className ? `composer__input ${className}` : 'composer__input'}
      value={value}
      rows={minRows}
      onChange={(event) => onValueChange(event.target.value)}
      onKeyDown={handleKeyDown}
      onPaste={onPaste}
      onCompositionStart={() => { composing.current = true; }}
      onCompositionEnd={() => { composing.current = false; }}
    />
  );
});
